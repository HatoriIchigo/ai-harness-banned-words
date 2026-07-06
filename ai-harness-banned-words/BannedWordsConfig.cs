using System.Collections;

namespace ai_harness_banned_words;

/// <summary>禁止ワード 1 件。<see cref="IgnoreCase"/> が true なら大文字小文字を区別せず照合する。</summary>
public readonly record struct BannedWord(string Word, bool IgnoreCase);

/// <summary>1 エントリの禁止ワード規則。<see cref="Pattern"/> にマッチしたファイルへ各カテゴリを適用する。</summary>
public sealed class FileEntry
{
    public required string Pattern { get; init; }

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
///   - pattern: "src/main/python/**/*.py"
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

        var pattern = Get(map, "pattern")?.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            errors.Add($"files[{index}]: pattern が未設定です。");
            return;
        }

        var all = ParseWords(Get(map, "all"), index, "all", pattern, errors);
        var func = ParseWords(Get(map, "func_name"), index, "func_name", pattern, errors);
        var cls = ParseWords(Get(map, "class_name"), index, "class_name", pattern, errors);
        var var = ParseWords(Get(map, "var_name"), index, "var_name", pattern, errors);
        var hard = ParseWords(Get(map, "hardcode"), index, "hardcode", pattern, errors);

        var entry = new FileEntry
        {
            Pattern = pattern,
            All = all,
            FuncName = func,
            ClassName = cls,
            VarName = var,
            Hardcode = hard,
        };
        if (!entry.HasAny)
        {
            errors.Add($"files[{index}] (pattern='{pattern}'): all / func_name / class_name / var_name / hardcode のいずれも指定されていません。");
            return;
        }
        entries.Add(entry);
    }

    private static IReadOnlyList<BannedWord> ParseWords(
        object? raw, int index, string category, string pattern, List<string> errors)
    {
        var result = new List<BannedWord>();
        if (raw is null)
        {
            return result;
        }
        if (raw is not IList list || raw is string)
        {
            errors.Add($"files[{index}] (pattern='{pattern}'): {category} はリストである必要があります。");
            return result;
        }
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not IDictionary map)
            {
                errors.Add($"files[{index}] (pattern='{pattern}'): {category}[{i}] は word を持つマップである必要があります。");
                continue;
            }
            var word = Get(map, "word")?.ToString();
            if (string.IsNullOrEmpty(word))
            {
                errors.Add($"files[{index}] (pattern='{pattern}'): {category}[{i}] の word が未設定です。");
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
                    errors.Add($"files[{index}] (pattern='{pattern}'): {category}[{i}] の ignore_case は true/false を指定してください（値='{icRaw}'）。");
                }
            }
            result.Add(new BannedWord(word, ignoreCase));
        }
        return result;
    }

    private static object? Get(IDictionary map, string key) => map.Contains(key) ? map[key] : null;
}
