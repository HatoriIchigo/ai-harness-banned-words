using System.Collections;

namespace ai_harness_banned_words;

/// <summary>禁止ワード 1 件。<see cref="IgnoreCase"/> が true なら大文字小文字を区別せず照合する。</summary>
public readonly record struct BannedWord(string Word, bool IgnoreCase);

/// <summary>1 エントリの禁止ワード規則。<see cref="Patterns"/> にマッチしたファイルへ各カテゴリを適用する。</summary>
public sealed class FileEntry
{
    /// <summary>対象ファイルの glob。1 個以上で、いずれかにマッチすればこのエントリを適用する（OR）。</summary>
    public required IReadOnlyList<string> Patterns { get; init; }

    /// <summary>ファイル内のどこにあっても弾くワード（生テキスト部分一致。全言語対象）。</summary>
    public IReadOnlyList<BannedWord> All { get; init; } = Array.Empty<BannedWord>();

    /// <summary>関数/メソッド名に含まれてはならないワード（AST 対応言語のみ）。</summary>
    public IReadOnlyList<BannedWord> FuncName { get; init; } = Array.Empty<BannedWord>();

    /// <summary>クラス相当名に含まれてはならないワード（AST 対応言語のみ）。</summary>
    public IReadOnlyList<BannedWord> ClassName { get; init; } = Array.Empty<BannedWord>();

    /// <summary>変数名に含まれてはならないワード（AST 対応言語のみ）。</summary>
    public IReadOnlyList<BannedWord> VarName { get; init; } = Array.Empty<BannedWord>();

    /// <summary>ハードコード値（文字列/数値リテラル）に含まれてはならないワード（AST 対応言語のみ）。</summary>
    public IReadOnlyList<BannedWord> Hardcode { get; init; } = Array.Empty<BannedWord>();

    public bool HasAny =>
        All.Count > 0 || FuncName.Count > 0 || ClassName.Count > 0 || VarName.Count > 0 || Hardcode.Count > 0;

    public bool HasAstCategory =>
        FuncName.Count > 0 || ClassName.Count > 0 || VarName.Count > 0 || Hardcode.Count > 0;
}

/// <summary>
/// ai-harness-banned-words の設定を解釈・検証した結果。
///
/// スキーマ:
/// <code>
/// files:
///   - pattern:                   # 複数はリスト（いずれかに合致で適用＝OR）。1 つなら文字列でもよい
///       - "src/main/python/**/*.py"
///       - "src/test/python/**/*.py"
///     all:                       # どこにあっても弾く（生テキスト部分一致）
///       - word: fake
///         ignore_case: true
///     func_name:                 # 関数名に含まれてはならない
///       - word: tmp
///     class_name:                # クラス名に含まれてはならない
///       - word: ...
///     var_name:                  # 変数名に含まれてはならない
///       - word: ...
///     hardcode:                  # ハードコード値に含まれてはならない（url="localhost" 等）
///       - word: localhost
/// </code>
/// 各カテゴリは <c>{ word, ignore_case }</c> のリスト。<c>ignore_case</c> は省略時 false。
/// </summary>
public sealed class BannedWordsConfig
{
    public IReadOnlyList<FileEntry> Entries { get; }
    public IReadOnlyList<string> Errors { get; }

    public bool IsUsable => Errors.Count == 0 && Entries.Count > 0;

    private BannedWordsConfig(IReadOnlyList<FileEntry> entries, IReadOnlyList<string> errors)
    {
        Entries = entries;
        Errors = errors;
    }

    public static BannedWordsConfig Parse(IReadOnlyDictionary<string, object> config)
    {
        var entries = new List<FileEntry>();
        var errors = new List<string>();

        var filesRaw = config.TryGetValue("files", out var f) ? f : null;
        if (filesRaw is not IList filesList || filesRaw is string)
        {
            errors.Add("files が未設定、またはリストではありません。");
            return new BannedWordsConfig(entries, errors);
        }

        for (var i = 0; i < filesList.Count; i++)
        {
            ParseEntry(filesList[i], i, entries, errors);
        }
        if (entries.Count == 0 && errors.Count == 0)
        {
            errors.Add("files に有効なエントリがありません。");
        }
        return new BannedWordsConfig(entries, errors);
    }

    private static void ParseEntry(object? item, int index, List<FileEntry> entries, List<string> errors)
    {
        if (item is not IDictionary map)
        {
            errors.Add($"files[{index}]: マップである必要があります。");
            return;
        }

        var patterns = ParsePatterns(Get(map, "pattern"), index, errors);
        if (patterns is null)
        {
            return;
        }
        var patternLabel = FormatPatterns(patterns);

        var all = ParseWords(Get(map, "all"), index, "all", patternLabel, errors);
        var func = ParseWords(Get(map, "func_name"), index, "func_name", patternLabel, errors);
        var cls = ParseWords(Get(map, "class_name"), index, "class_name", patternLabel, errors);
        var var = ParseWords(Get(map, "var_name"), index, "var_name", patternLabel, errors);
        var hard = ParseWords(Get(map, "hardcode"), index, "hardcode", patternLabel, errors);

        var entry = new FileEntry
        {
            Patterns = patterns,
            All = all,
            FuncName = func,
            ClassName = cls,
            VarName = var,
            Hardcode = hard,
        };
        if (!entry.HasAny)
        {
            errors.Add($"files[{index}] (pattern={patternLabel}): all / func_name / class_name / var_name / hardcode のいずれも指定されていません。");
            return;
        }
        entries.Add(entry);
    }

    /// <summary>
    /// <c>pattern</c> を解釈する。1 つなら文字列、複数ならリストで書ける（リストは OR）。
    /// 未設定・空・空要素混在は設定エラーとして <c>null</c> を返す（エントリごと捨てる）。
    /// </summary>
    private static IReadOnlyList<string>? ParsePatterns(object? raw, int index, List<string> errors)
    {
        // 文字列を先に除く（string も IList 実装ではないが、Parse の files 判定と同じ書き方で意図を揃える）。
        if (raw is not string && raw is IList list)
        {
            if (list.Count == 0)
            {
                errors.Add($"files[{index}]: pattern が空のリストです。");
                return null;
            }
            var patterns = new List<string>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i]?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(item))
                {
                    errors.Add($"files[{index}]: pattern[{i}] が空です。");
                    return null;
                }
                patterns.Add(item);
            }
            return patterns;
        }

        var single = raw?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(single))
        {
            errors.Add($"files[{index}]: pattern が未設定です。");
            return null;
        }
        return new[] { single };
    }

    /// <summary>エラーメッセージ用の pattern 表示。単一なら <c>'a'</c>、複数なら <c>'a', 'b'</c>。</summary>
    private static string FormatPatterns(IReadOnlyList<string> patterns) =>
        string.Join(", ", patterns.Select(p => $"'{p}'"));

    private static IReadOnlyList<BannedWord> ParseWords(
        object? raw, int index, string category, string patternLabel, List<string> errors)
    {
        var result = new List<BannedWord>();
        if (raw is null)
        {
            return result;
        }
        if (raw is not IList list || raw is string)
        {
            errors.Add($"files[{index}] (pattern={patternLabel}): {category} はリストである必要があります。");
            return result;
        }
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not IDictionary map)
            {
                errors.Add($"files[{index}] (pattern={patternLabel}): {category}[{i}] は word を持つマップである必要があります。");
                continue;
            }
            var word = Get(map, "word")?.ToString();
            if (string.IsNullOrEmpty(word))
            {
                errors.Add($"files[{index}] (pattern={patternLabel}): {category}[{i}] の word が未設定です。");
                continue;
            }
            var ignoreCase = false;
            var icRaw = Get(map, "ignore_case");
            if (icRaw is not null)
            {
                if (bool.TryParse(icRaw.ToString(), out var b))
                {
                    ignoreCase = b;
                }
                else
                {
                    errors.Add($"files[{index}] (pattern={patternLabel}): {category}[{i}] の ignore_case は true/false を指定してください（値='{icRaw}'）。");
                }
            }
            result.Add(new BannedWord(word, ignoreCase));
        }
        return result;
    }

    private static object? Get(IDictionary map, string key) => map.Contains(key) ? map[key] : null;
}
