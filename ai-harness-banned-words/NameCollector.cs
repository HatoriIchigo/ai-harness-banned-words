using TreeSitter;

namespace ai_harness_banned_words;

/// <summary>収集した識別子・リテラル 1 件（テキストと行番号）。</summary>
public readonly record struct Sym(string Text, int Line);

/// <summary>ソース 1 ファイルから AST 解析で取り出した、カテゴリ別のシンボル集合。</summary>
public sealed class SymbolInfo
{
    public IReadOnlyList<Sym> FuncNames { get; init; } = Array.Empty<Sym>();
    public IReadOnlyList<Sym> ClassNames { get; init; } = Array.Empty<Sym>();
    public IReadOnlyList<Sym> VarNames { get; init; } = Array.Empty<Sym>();
    /// <summary>ハードコード値（文字列・数値リテラルの生テキスト。文字列は引用符を含む）。</summary>
    public IReadOnlyList<Sym> Hardcodes { get; init; } = Array.Empty<Sym>();
}

/// <summary>
/// tree-sitter（TreeSitter.DotNet）で対象言語のソースを AST 解析し、関数名・クラス名・変数名・
/// ハードコード値（文字列/数値リテラル）を収集する。ノード型は各言語の文法で実測した値を用いる。
/// AST 対応言語は C/C++・Java・Python・Rust・Go・TypeScript・bash（PowerShell は grammar が無く非対応）。
/// </summary>
public static class NameCollector
{
    /// <summary>拡張子 → tree-sitter の言語 id。ここに無い拡張子は AST 非対応（all のみ対象）。</summary>
    private static readonly Dictionary<string, string> ExtToLang = new(StringComparer.OrdinalIgnoreCase)
    {
        [".c"] = "c", [".h"] = "c",
        [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp", [".c++"] = "cpp",
        [".hpp"] = "cpp", [".hh"] = "cpp", [".hxx"] = "cpp",
        [".java"] = "java",
        [".py"] = "python", [".pyi"] = "python",
        [".rs"] = "rust",
        [".go"] = "go",
        [".ts"] = "typescript", [".mts"] = "typescript", [".cts"] = "typescript",
        [".tsx"] = "tsx",
        [".sh"] = "bash", [".bash"] = "bash",
    };

    /// <summary>言語 id → 関数/メソッド定義のノード型。</summary>
    private static readonly Dictionary<string, HashSet<string>> FuncTypes = new(StringComparer.Ordinal)
    {
        ["c"] = new(StringComparer.Ordinal) { "function_definition" },
        ["cpp"] = new(StringComparer.Ordinal) { "function_definition" },
        ["java"] = new(StringComparer.Ordinal) { "method_declaration", "constructor_declaration" },
        ["python"] = new(StringComparer.Ordinal) { "function_definition" },
        ["rust"] = new(StringComparer.Ordinal) { "function_item" },
        ["go"] = new(StringComparer.Ordinal) { "function_declaration", "method_declaration" },
        ["typescript"] = new(StringComparer.Ordinal)
            { "function_declaration", "generator_function_declaration", "method_definition" },
        ["tsx"] = new(StringComparer.Ordinal)
            { "function_declaration", "generator_function_declaration", "method_definition" },
        ["bash"] = new(StringComparer.Ordinal) { "function_definition" },
    };

    /// <summary>言語 id → クラス相当定義のノード型（無い言語はエントリ無し）。</summary>
    private static readonly Dictionary<string, HashSet<string>> ClassTypes = new(StringComparer.Ordinal)
    {
        ["cpp"] = new(StringComparer.Ordinal) { "class_specifier", "struct_specifier" },
        ["java"] = new(StringComparer.Ordinal)
            { "class_declaration", "interface_declaration", "enum_declaration", "record_declaration" },
        ["python"] = new(StringComparer.Ordinal) { "class_definition" },
        ["typescript"] = new(StringComparer.Ordinal)
            { "class_declaration", "abstract_class_declaration", "interface_declaration", "enum_declaration" },
        ["tsx"] = new(StringComparer.Ordinal)
            { "class_declaration", "abstract_class_declaration", "interface_declaration", "enum_declaration" },
    };

    /// <summary>名前として採用する識別子ノード型。</summary>
    private static readonly HashSet<string> NameTypes = new(StringComparer.Ordinal)
        { "identifier", "field_identifier", "property_identifier", "type_identifier", "word", "name" };

    /// <summary>言語 id → 文字列リテラルの wrapper ノード型（配下へは降りない）。</summary>
    private static readonly Dictionary<string, HashSet<string>> StringTypes = new(StringComparer.Ordinal)
    {
        ["c"] = new(StringComparer.Ordinal) { "string_literal" },
        ["cpp"] = new(StringComparer.Ordinal) { "string_literal", "raw_string_literal", "concatenated_string" },
        ["java"] = new(StringComparer.Ordinal) { "string_literal" },
        ["python"] = new(StringComparer.Ordinal) { "string" },
        ["rust"] = new(StringComparer.Ordinal) { "string_literal", "raw_string_literal" },
        ["go"] = new(StringComparer.Ordinal) { "interpreted_string_literal", "raw_string_literal" },
        ["typescript"] = new(StringComparer.Ordinal) { "string", "template_string" },
        ["tsx"] = new(StringComparer.Ordinal) { "string", "template_string" },
        ["bash"] = new(StringComparer.Ordinal) { "string", "raw_string" },
    };

    /// <summary>言語 id → 数値リテラルのノード型。</summary>
    private static readonly Dictionary<string, HashSet<string>> NumberTypes = new(StringComparer.Ordinal)
    {
        ["c"] = new(StringComparer.Ordinal) { "number_literal" },
        ["cpp"] = new(StringComparer.Ordinal) { "number_literal" },
        ["java"] = new(StringComparer.Ordinal)
        {
            "decimal_integer_literal", "hex_integer_literal", "octal_integer_literal",
            "binary_integer_literal", "decimal_floating_point_literal", "hex_floating_point_literal",
        },
        ["python"] = new(StringComparer.Ordinal) { "integer", "float" },
        ["rust"] = new(StringComparer.Ordinal) { "integer_literal", "float_literal" },
        ["go"] = new(StringComparer.Ordinal) { "int_literal", "float_literal", "imaginary_literal" },
        ["typescript"] = new(StringComparer.Ordinal) { "number" },
        ["tsx"] = new(StringComparer.Ordinal) { "number" },
        ["bash"] = new(StringComparer.Ordinal),
    };

    public static bool TryGetLanguageId(string filePath, out string languageId)
    {
        var ext = Path.GetExtension(filePath);
        return ExtToLang.TryGetValue(ext, out languageId!);
    }

    /// <summary>その拡張子が AST 対応か（func/class/var/hardcode を解析できるか）。</summary>
    public static bool IsAstSupported(string filePath) => TryGetLanguageId(filePath, out _);

    private sealed class Ctx
    {
        public required string Lang { get; init; }
        public required HashSet<string> FuncTypes { get; init; }
        public HashSet<string>? ClassTypes { get; init; }
        public required HashSet<string> StringTypes { get; init; }
        public required HashSet<string> NumberTypes { get; init; }
        public List<Sym> Funcs { get; } = new();
        public List<Sym> Classes { get; } = new();
        public List<Sym> Vars { get; } = new();
        public List<Sym> Hardcodes { get; } = new();
    }

    /// <summary>ソースを解析しシンボルを収集する。<paramref name="lang"/> は tree-sitter の言語 id。</summary>
    public static SymbolInfo Collect(string lang, string source)
    {
        if (!FuncTypes.TryGetValue(lang, out var funcTypes))
        {
            return new SymbolInfo();
        }
        var ctx = new Ctx
        {
            Lang = lang,
            FuncTypes = funcTypes,
            ClassTypes = ClassTypes.TryGetValue(lang, out var ct) ? ct : null,
            StringTypes = StringTypes.TryGetValue(lang, out var st) ? st : new(StringComparer.Ordinal),
            NumberTypes = NumberTypes.TryGetValue(lang, out var nt) ? nt : new(StringComparer.Ordinal),
        };

        using var language = new Language(lang);
        using var parser = new Parser(language);
        using var tree = parser.Parse(source);
        if (tree is null)
        {
            return new SymbolInfo();
        }
        Visit(tree.RootNode, ctx);

        return new SymbolInfo
        {
            FuncNames = ctx.Funcs,
            ClassNames = ctx.Classes,
            VarNames = ctx.Vars,
            Hardcodes = ctx.Hardcodes,
        };
    }

    private static void Visit(Node node, Ctx ctx)
    {
        var type = node.Type;

        // ハードコード（文字列/数値リテラル）。wrapper で採取し配下へは降りない。
        if (ctx.StringTypes.Contains(type) || ctx.NumberTypes.Contains(type))
        {
            ctx.Hardcodes.Add(new Sym(node.Text ?? "", Line(node)));
            return;
        }

        // 関数/メソッド名。
        if (ctx.FuncTypes.Contains(type))
        {
            var name = DefName(node);
            if (name is not null)
            {
                ctx.Funcs.Add(name.Value);
            }
        }

        // クラス相当名。
        if (ctx.ClassTypes is not null && ctx.ClassTypes.Contains(type))
        {
            var name = DefName(node);
            if (name is not null)
            {
                ctx.Classes.Add(name.Value);
            }
        }

        // 変数名（言語別）。
        CollectVars(node, ctx);

        foreach (var child in node.NamedChildren)
        {
            Visit(child, ctx);
        }
    }

    /// <summary>定義ノードの名前を、本体・引数リストへ降りずに最善努力で抽出する。</summary>
    private static Sym? DefName(Node node, int depth = 0)
    {
        if (depth > 3)
        {
            return null;
        }
        foreach (var child in node.NamedChildren)
        {
            var t = child.Type;
            if (NameTypes.Contains(t))
            {
                return new Sym(child.Text ?? "", Line(child));
            }
            if (t.Contains("block") || t.Contains("body") || t.Contains("statement")
                || t is "declaration_list" or "parameters" or "parameter_list" or "formal_parameters"
                    or "class_body" or "enum_body")
            {
                continue;
            }
            var nested = DefName(child, depth + 1);
            if (nested is not null)
            {
                return nested;
            }
        }
        return null;
    }

    /// <summary>変数宣言に現れる名前を言語別に収集する（宣言子のみ。参照・初期化子は対象外）。</summary>
    private static void CollectVars(Node node, Ctx ctx)
    {
        var type = node.Type;
        switch (ctx.Lang)
        {
            case "java":
                if (type is "variable_declarator" or "formal_parameter")
                {
                    AddFirstName(node, ctx.Vars);
                }
                break;
            case "typescript":
            case "tsx":
                if (type is "variable_declarator" or "required_parameter" or "optional_parameter"
                    or "public_field_definition")
                {
                    AddFirstName(node, ctx.Vars);
                }
                break;
            case "python":
                if (type == "assignment")
                {
                    var lhs = node.NamedChildren.FirstOrDefault();
                    if (lhs is not null && lhs.Type == "identifier")
                    {
                        ctx.Vars.Add(new Sym(lhs.Text ?? "", Line(lhs)));
                    }
                }
                else if (type is "typed_parameter" or "default_parameter")
                {
                    AddFirstName(node, ctx.Vars);
                }
                break;
            case "rust":
                if (type == "let_declaration")
                {
                    AddFirstName(node, ctx.Vars);
                }
                else if (type == "parameter")
                {
                    AddFirstName(node, ctx.Vars);
                }
                break;
            case "go":
                if (type is "var_spec" or "const_spec" or "parameter_declaration")
                {
                    // これらは宣言名の identifier を直下に持つ（型・初期化子は identifier 以外か expression_list 配下）。
                    foreach (var c in node.NamedChildren)
                    {
                        if (c.Type == "identifier")
                        {
                            ctx.Vars.Add(new Sym(c.Text ?? "", Line(c)));
                        }
                    }
                }
                else if (type == "short_var_declaration")
                {
                    // 左辺は expression_list。右辺（参照）を拾わないよう左辺のみを対象にする。
                    var left = node.NamedChildren.FirstOrDefault();
                    if (left is not null)
                    {
                        foreach (var c in left.NamedChildren)
                        {
                            if (c.Type == "identifier")
                            {
                                ctx.Vars.Add(new Sym(c.Text ?? "", Line(c)));
                            }
                        }
                    }
                }
                break;
            case "c":
            case "cpp":
                if (type is "declaration" or "field_declaration" or "parameter_declaration")
                {
                    var name = CDeclaratorName(node);
                    if (name is not null)
                    {
                        ctx.Vars.Add(name.Value);
                    }
                }
                break;
            case "bash":
                if (type == "variable_assignment")
                {
                    foreach (var c in node.NamedChildren)
                    {
                        if (c.Type == "variable_name")
                        {
                            ctx.Vars.Add(new Sym(c.Text ?? "", Line(c)));
                        }
                    }
                }
                break;
        }
    }

    /// <summary>直下（1 段）の名前トークンを 1 つ取り出して追加する。</summary>
    private static void AddFirstName(Node node, List<Sym> acc)
    {
        foreach (var child in node.NamedChildren)
        {
            if (NameTypes.Contains(child.Type))
            {
                acc.Add(new Sym(child.Text ?? "", Line(child)));
                return;
            }
        }
    }

    /// <summary>C/C++ 宣言の宣言子から変数名を取り出す（function_declarator は関数なので除外、初期化子には降りない）。</summary>
    private static Sym? CDeclaratorName(Node node, int depth = 0)
    {
        if (depth > 5)
        {
            return null;
        }
        foreach (var child in node.NamedChildren)
        {
            var t = child.Type;
            if (t == "identifier" || t == "field_identifier")
            {
                return new Sym(child.Text ?? "", Line(child));
            }
            if (t == "function_declarator")
            {
                continue; // 関数宣言子は変数ではない。
            }
            if (t.EndsWith("_declarator") || t == "init_declarator")
            {
                var nested = CDeclaratorName(child, depth + 1);
                if (nested is not null)
                {
                    return nested;
                }
            }
        }
        return null;
    }

    private static int Line(Node node) => node.StartPosition.Row + 1;
}
