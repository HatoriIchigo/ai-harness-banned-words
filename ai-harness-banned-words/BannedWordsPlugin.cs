using System.Text;
using System.Text.Json.Nodes;
using ai_harness_baselib;

namespace ai_harness_banned_words;

/// <summary>
/// 禁止ワード規約を強制するプラグイン。書き込み系ツール（Write / Edit / MultiEdit）の <c>PostToolUse</c> で
/// 発火し、書き込んだファイルを検査して設定の禁止ワードに触れたら deny する。
///
/// カテゴリ:
///   all        … ファイル内のどこにあっても弾く（生テキスト部分一致。全言語対象）
///   func_name  … 関数/メソッド名に含まれてはならない（AST 対応言語のみ）
///   class_name … クラス相当名に含まれてはならない（AST 対応言語のみ）
///   var_name   … 変数名に含まれてはならない（AST 対応言語のみ）
///   hardcode   … ハードコード値（文字列/数値リテラル）に含まれてはならない（AST 対応言語のみ）
///
/// 判定:
///   1. 設定が使用不可               → deny（フェイルクローズ）
///   2. pattern にマッチ（先頭優先）  → all を生テキスト照合。AST 対応言語なら名前/値も照合。違反あれば deny
///   3. どの pattern にもマッチせず    → 許可（管理対象外）
///
/// all は言語に依らず動作する。func_name/class_name/var_name/hardcode は AST 対応言語
/// （C/C++・Java・Python・Rust・Go・TypeScript・bash）でのみ評価し、非対応（PowerShell 等）では該当カテゴリを飛ばす。
/// </summary>
public sealed class BannedWordsPlugin : PluginBase
{
    public override string PluginName => "ai-harness-banned-words";

    public override string Description =>
        "禁止ワードを生テキストと AST（関数名・クラス名・変数名・定数）で検出する";

    public override IReadOnlyList<string> Events => new[] { "PostToolUse" };

    public override string ConfigName => "ai-harness-banned-words.yml";

    /// <summary>埋め込み rule（<c>banned-words.rule.md</c>）を各プロジェクトの <c>.claude/rules</c> へ配布する。</summary>
    public override bool ProvidesRule => true;

    private static readonly HashSet<string> TargetTools =
        new(StringComparer.Ordinal) { "Write", "Edit", "MultiEdit" };

    /// <summary>reason に列挙する違反の最大件数。</summary>
    private const int MaxReportedViolations = 20;

    public override IEnumerable<LogEntry> Init()
    {
        yield return LogEntry.Info("初期化");
    }

    public override IEnumerable<LogEntry> Action(HookData data, PluginResult result)
    {
        if (data.Event != HookEvent.PostToolUse)
        {
            yield break;
        }
        var toolName = data.ToolName;
        if (toolName is null || !TargetTools.Contains(toolName))
        {
            yield break;
        }

        var filePath = ExtractFilePath(data);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            yield return LogEntry.Debug($"file_path を取得できないため検査スキップ（tool={toolName}）");
            yield break;
        }

        var config = BannedWordsConfig.Parse(Config);

        // 1. 設定が使用不可ならフェイルクローズで deny。
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning($"設定が使用不可のため deny（フェイルクローズ）: {filePath}");
            result.ExitCode = 2;
            result.Reason = BuildConfigErrorReason(config.Errors);
            yield break;
        }

        // 2. 先頭でマッチした pattern の規則を適用。
        FileEntry? matched = null;
        foreach (var entry in config.Entries)
        {
            if (GlobMatcher.IsMatch(entry.Pattern, filePath))
            {
                matched = entry;
                break;
            }
        }
        if (matched is null)
        {
            yield return LogEntry.Debug($"どの pattern にもマッチせず対象外: {filePath}");
            yield break;
        }
        var rule = matched;

        string? source = null;
        string? readError = null;
        try
        {
            source = File.ReadAllText(filePath);
        }
        catch (Exception e)
        {
            readError = $"ファイルを読めないため検査スキップ: {filePath} ({e.GetType().Name})";
        }
        if (readError is not null)
        {
            yield return LogEntry.Warning(readError);
            yield break;
        }

        var violations = new List<string>();

        // all: 生テキスト部分一致（言語非依存）。
        foreach (var bw in rule.All)
        {
            var line = FindLine(source!, bw.Word, bw.IgnoreCase);
            if (line > 0)
            {
                violations.Add($"禁止ワード '{bw.Word}' がファイル内に存在（{line} 行目, all）");
            }
        }

        // AST カテゴリ: 対応言語のみ。
        if (rule.HasAstCategory && NameCollector.TryGetLanguageId(filePath, out var languageId))
        {
            SymbolInfo info;
            string? analyzeError = null;
            try
            {
                info = NameCollector.Collect(languageId, source!);
            }
            catch (Exception e)
            {
                analyzeError = $"AST 解析に失敗（{languageId}）: {filePath} ({e.GetType().Name}: {e.Message})";
                info = new SymbolInfo();
            }
            if (analyzeError is not null)
            {
                yield return LogEntry.Error(analyzeError);
                yield break;
            }

            CheckSymbols(rule.FuncName, info.FuncNames, "関数名", violations);
            CheckSymbols(rule.ClassName, info.ClassNames, "クラス名", violations);
            CheckSymbols(rule.VarName, info.VarNames, "変数名", violations);
            CheckHardcode(rule.Hardcode, info.Hardcodes, violations);
        }

        if (violations.Count == 0)
        {
            yield return LogEntry.Debug($"禁止ワード規約 OK: {filePath}");
            yield break;
        }

        foreach (var v in violations)
        {
            yield return LogEntry.Warning($"禁止ワード規約違反: {filePath}: {v}");
        }
        result.ExitCode = 2;
        result.Reason = BuildViolationReason(filePath, violations);
    }

    /// <summary>シンボル名（func/class/var）に禁止ワードが部分一致するものを違反へ。</summary>
    private static void CheckSymbols(
        IReadOnlyList<BannedWord> words, IReadOnlyList<Sym> symbols, string kindLabel, List<string> violations)
    {
        foreach (var bw in words)
        {
            var cmp = bw.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var sym in symbols)
            {
                if (sym.Text.Contains(bw.Word, cmp))
                {
                    violations.Add($"禁止された{kindLabel}: '{sym.Text}'（{sym.Line} 行目）が '{bw.Word}' を含む");
                }
            }
        }
    }

    /// <summary>ハードコード値（リテラルの生テキスト）に禁止ワードが部分一致するものを違反へ。</summary>
    private static void CheckHardcode(
        IReadOnlyList<BannedWord> words, IReadOnlyList<Sym> literals, List<string> violations)
    {
        foreach (var bw in words)
        {
            var cmp = bw.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var lit in literals)
            {
                if (lit.Text.Contains(bw.Word, cmp))
                {
                    violations.Add($"禁止されたハードコード値: {Trim(lit.Text)}（{lit.Line} 行目）が '{bw.Word}' を含む");
                }
            }
        }
    }

    /// <summary>生テキスト中に word が現れる最初の行番号（1 始まり）。無ければ 0。</summary>
    private static int FindLine(string source, string word, bool ignoreCase)
    {
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var idx = source.IndexOf(word, cmp);
        if (idx < 0)
        {
            return 0;
        }
        var line = 1;
        for (var i = 0; i < idx; i++)
        {
            if (source[i] == '\n')
            {
                line++;
            }
        }
        return line;
    }

    private static string Trim(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "''";
        }
        var oneLine = text.ReplaceLineEndings(" ");
        return "'" + (oneLine.Length > 40 ? oneLine[..40] + "…" : oneLine) + "'";
    }

    private static string BuildConfigErrorReason(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.Append("ai-harness-banned-words の設定が不正なため、ファイルの書き込みをブロックしました（フェイルクローズ）。\n");
        sb.Append("ai-harness-banned-words.yml を修正してください:\n- ");
        sb.Append(string.Join("\n- ", errors));
        return sb.ToString();
    }

    private static string BuildViolationReason(string filePath, IReadOnlyList<string> violations)
    {
        var shown = violations.Take(MaxReportedViolations).ToList();
        var sb = new StringBuilder();
        sb.Append("禁止ワード規約に違反しています: '").Append(filePath).Append("'\n\n");
        sb.Append("違反内容:\n- ");
        sb.Append(string.Join("\n- ", shown));
        if (violations.Count > shown.Count)
        {
            sb.Append($"\n- …ほか {violations.Count - shown.Count} 件");
        }
        sb.Append("\n\n禁止ワードを取り除いてください。");
        return sb.ToString();
    }

    private static string? ExtractFilePath(HookData data) =>
        AsString(GetMember(data.ToolInput, "file_path")) ?? data.FilePath;

    private static JsonNode? GetMember(JsonNode? node, string name) =>
        node is JsonObject obj && obj.TryGetPropertyValue(name, out var v) ? v : null;

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
