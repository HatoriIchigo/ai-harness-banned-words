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
/// <c>pattern</c> は 1 エントリに複数書ける（リストにするといずれかに合致で対象＝OR）。
///
/// all は言語に依らず動作する。func_name/class_name/var_name/hardcode は AST 対応言語
/// （C/C++・Java・Python・Rust・Go・TypeScript・bash）でのみ評価し、非対応（PowerShell 等）では該当カテゴリを飛ばす。
///
/// hook とは別に、<c>ai-harness-main --fire</c> の能動スキャン（<see cref="Fire"/>）で既存ツリー全体を
/// 一括点検できる。走査対象は設定の <c>fire.exclude</c>／<c>fire.gitignore</c> で絞る。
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
            result.Reason = BuildConfigErrorReason(config.Errors, "ファイルの書き込みをブロックしました");
            yield break;
        }

        // 2. 先頭でマッチした pattern の規則を適用。
        var rule = MatchRule(config, filePath);
        if (rule is null)
        {
            yield return LogEntry.Debug($"どの pattern にもマッチせず対象外: {filePath}");
            yield break;
        }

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

        var inspection = Inspect(filePath, source!, rule);
        if (inspection.Error is { } analyzeError)
        {
            yield return LogEntry.Error(analyzeError);
            yield break;
        }
        var violations = inspection.Violations;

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

    /// <summary>
    /// 能動スキャン。<c>ai-harness-main --fire</c> から起動され、<paramref name="projectRoot"/> 配下を走査して、
    /// <c>files</c> の <c>pattern</c> に合致する全ファイルを検査し、禁止ワードに触れるものがあれば exit 2（検出）。
    /// 走査対象は <c>fire.exclude</c>／<c>fire.gitignore</c> で絞る。
    ///
    /// hook（<see cref="Action"/>）が書き込みごとに 1 ファイルを検査するのに対し、こちらは既存ツリー全体を
    /// 一括点検する。hook のゲートではないため、非 0 は「差し戻し」ではなく検出結果のレポート表示。
    /// </summary>
    public override IEnumerable<LogEntry> Fire(string projectRoot, PluginResult result)
    {
        var config = BannedWordsConfig.Parse(Config);

        // 設定が使えなければ検査対象・禁止ワードを決められない（Action と同じフェイルクローズ）。
        if (!config.IsUsable)
        {
            yield return LogEntry.Warning("設定が使用不可のためスキャンできない（フェイルクローズ）");
            result.ExitCode = 2;
            result.Reason = BuildConfigErrorReason(config.Errors, "スキャンできませんでした");
            yield break;
        }

        var options = FireScanner.ReadOptions(Config);
        yield return LogEntry.Info(
            $"禁止ワードスキャン開始 root={projectRoot} 除外パターン=[{string.Join(", ", options.Exclude)}] gitignore={options.Gitignore}");

        var scan = FireScanner.Collect(projectRoot, options);
        if (scan.Warning is { } warning)
        {
            yield return LogEntry.Warning(warning);
        }

        var targets = SelectTargets(scan.Files, config);
        yield return LogEntry.Debug($"検査対象ファイル数: {targets.Count}（走査 {scan.Files.Count} 件）");

        var findings = new List<FileFinding>();
        foreach (var target in targets)
        {
            string? source = null;
            string? readError = null;
            try
            {
                source = File.ReadAllText(target.Path);
            }
            catch (Exception e)
            {
                readError = $"ファイルを読めないため検査スキップ: {target.Path} ({e.GetType().Name})";
            }
            if (readError is not null)
            {
                yield return LogEntry.Warning(readError);
                continue;
            }

            var inspection = Inspect(target.Path, source!, target.Rule);
            if (inspection.Error is { } analyzeError)
            {
                // 1 ファイルの解析失敗でスキャン全体を止めない（Action は書き込み 1 件のため中断する）。
                yield return LogEntry.Error(analyzeError);
                continue;
            }
            if (inspection.Violations.Count == 0)
            {
                continue;
            }
            yield return LogEntry.Warning($"禁止ワード規約違反 {inspection.Violations.Count} 件: {target.Path}");
            findings.Add(new FileFinding(target.Path, inspection.Violations));
        }

        if (findings.Count == 0)
        {
            yield return LogEntry.Info("禁止ワードに触れるファイルは見つからない");
            yield break; // ExitCode 0（許可）のまま
        }

        yield return LogEntry.Warning($"禁止ワードに触れるファイルを {findings.Count} 件検出");
        result.ExitCode = 2;
        result.Reason = BuildFireReason(findings);
    }

    /// <summary>
    /// 走査したファイルから検査対象を選ぶ。pattern に合致するもの（複数マッチは先頭優先）だけを、
    /// 適用する規則とともに残す。<c>all</c> が言語非依存で効くため、file-rules と違い AST 対応言語に絞らない
    /// （AST カテゴリのみ <see cref="Inspect"/> 内で対応言語に限定して評価する）。
    /// </summary>
    private static List<FireTarget> SelectTargets(IReadOnlyList<string> files, BannedWordsConfig config)
    {
        var targets = new List<FireTarget>();
        foreach (var file in files)
        {
            if (MatchRule(config, file) is { } rule)
            {
                targets.Add(new FireTarget(file, rule));
            }
        }
        return targets;
    }

    /// <summary>pattern に合致する最初のエントリ（先頭優先）。合致しなければ null（管理対象外）。</summary>
    private static FileEntry? MatchRule(BannedWordsConfig config, string filePath)
    {
        foreach (var entry in config.Entries)
        {
            if (MatchesAny(entry, filePath))
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>エントリの <c>pattern</c> のいずれかに合致するか（OR）。</summary>
    private static bool MatchesAny(FileEntry entry, string path)
    {
        foreach (var pattern in entry.Patterns)
        {
            if (GlobMatcher.IsMatch(pattern, path))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 1 ファイルを規則に照らして検査する。<c>all</c> は生テキスト部分一致で言語非依存に評価し、
    /// AST カテゴリは対応言語のときだけ評価する。AST 解析に失敗したら <see cref="Inspection.Error"/> を返す
    /// （その場合 <see cref="Inspection.Violations"/> は未確定として扱う）。
    /// </summary>
    private static Inspection Inspect(string filePath, string source, FileEntry rule)
    {
        var violations = new List<string>();

        // all: 生テキスト部分一致（言語非依存）。
        foreach (var bw in rule.All)
        {
            var line = FindLine(source, bw.Word, bw.IgnoreCase);
            if (line > 0)
            {
                violations.Add($"禁止ワード '{bw.Word}' がファイル内に存在（{line} 行目, all）");
            }
        }

        // AST カテゴリ: 対応言語のみ。
        if (rule.HasAstCategory && NameCollector.TryGetLanguageId(filePath, out var languageId))
        {
            SymbolInfo info;
            try
            {
                info = NameCollector.Collect(languageId, source);
            }
            catch (Exception e)
            {
                return new Inspection(
                    violations, $"AST 解析に失敗（{languageId}）: {filePath} ({e.GetType().Name}: {e.Message})");
            }

            CheckSymbols(rule.FuncName, info.FuncNames, "関数名", violations);
            CheckSymbols(rule.ClassName, info.ClassNames, "クラス名", violations);
            CheckSymbols(rule.VarName, info.VarNames, "変数名", violations);
            CheckHardcode(rule.Hardcode, info.Hardcodes, violations);
        }
        return new Inspection(violations, null);
    }

    /// <summary>検査 1 件の結果。<see cref="Error"/> が非 null なら解析に失敗し、違反を判定できていない。</summary>
    private readonly record struct Inspection(IReadOnlyList<string> Violations, string? Error);

    /// <summary>スキャンの検査対象 1 件（パス・適用する規則）。</summary>
    private readonly record struct FireTarget(string Path, FileEntry Rule);

    /// <summary>スキャンで違反が見つかったファイル 1 件。</summary>
    private readonly record struct FileFinding(string Path, IReadOnlyList<string> Violations);

    /// <summary>reason に列挙する違反ファイルの最大件数と、1 ファイルあたりの違反の最大件数。</summary>
    private const int MaxReportedFiles = 50;
    private const int MaxReportedPerFile = 5;

    private static string BuildFireReason(IReadOnlyList<FileFinding> findings)
    {
        var sb = new StringBuilder();
        sb.Append("禁止ワード規約に違反しているファイルが ").Append(findings.Count).Append(" 件あります:\n");
        foreach (var finding in findings.Take(MaxReportedFiles))
        {
            sb.Append("- ").Append(finding.Path).Append('\n');
            foreach (var violation in finding.Violations.Take(MaxReportedPerFile))
            {
                sb.Append("    - ").Append(violation).Append('\n');
            }
            if (finding.Violations.Count > MaxReportedPerFile)
            {
                sb.Append("    - …ほか ").Append(finding.Violations.Count - MaxReportedPerFile).Append(" 件\n");
            }
        }
        if (findings.Count > MaxReportedFiles)
        {
            sb.Append("- …ほか ").Append(findings.Count - MaxReportedFiles).Append(" ファイル\n");
        }
        sb.Append("\n禁止ワードを取り除いてください。");
        return sb.ToString();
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

    /// <summary>
    /// 設定不正時の reason。hook（<see cref="Action"/>）は書き込みをブロックした旨、
    /// 能動スキャン（<see cref="Fire"/>）は何もブロックしていないためスキャン不能の旨を伝える。
    /// </summary>
    private static string BuildConfigErrorReason(IReadOnlyList<string> errors, string consequence)
    {
        var sb = new StringBuilder();
        sb.Append("ai-harness-banned-words の設定が不正なため、").Append(consequence).Append("（フェイルクローズ）。\n");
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
