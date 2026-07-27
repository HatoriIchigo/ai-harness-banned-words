# ai-harness-banned-words

> 禁止ワード（どこにでも／関数名・クラス名・変数名／ハードコード値）を検出する ai-harness プラグイン。

書き込み系ツール（`Write` / `Edit` / `MultiEdit`）の `PostToolUse` で発火し、書き込んだファイルを検査する。設定 `files` のエントリで定めた禁止ワードに触れたら **deny（exit 2）** する。`all` は生テキスト検索、名前・ハードコードのカテゴリは **tree-sitter の AST 解析** による。

PostToolUse のため書き込み自体は止められない。deny 時は違反内容を reason で返し、Claude が禁止ワードを取り除く。

## カテゴリ

| カテゴリ | 対象 | 解析 |
|---|---|---|
| `all` | ファイル内のどこにあっても（コメント・文字列・コード） | 生テキスト部分一致（全言語） |
| `func_name` | 関数/メソッド名 | AST |
| `class_name` | クラス相当名 | AST |
| `var_name` | 変数名（宣言） | AST |
| `hardcode` | ハードコード値（文字列/数値リテラル） | AST |

- 各カテゴリは `{ word, ignore_case }` のリスト。`ignore_case` は省略時 `false`（大文字小文字を区別）。
- 一致は**部分一致**。`word: fake` は `fakeUser` / `UserFake` / `get_fake_data` すべてに当たる。`hardcode` の `word: localhost` は `"localhost:8080"` に当たる。
- `hardcode` はリテラルの値のみを対象にする（同じ文字列がコメントや変数名にあっても `hardcode` では当たらない。それを弾きたい場合は `all` を使う）。

## 対象言語

| 言語 | 拡張子 | all | func_name | class_name | var_name | hardcode |
|---|---|:---:|:---:|:---:|:---:|:---:|
| C | `.c` `.h` | ✅ | ✅ | — | ✅ | ✅ |
| C++ | `.cpp` `.cc` `.cxx` `.hpp` `.hh` `.hxx` | ✅ | ✅ | ✅ | ✅ | ✅ |
| Java | `.java` | ✅ | ✅ | ✅ | ✅ | ✅ |
| Python | `.py` `.pyi` | ✅ | ✅ | ✅ | ✅ | ✅ |
| Rust | `.rs` | ✅ | ✅ | — | ✅ | ✅ |
| Go | `.go` | ✅ | ✅ | — | ✅ | ✅ |
| TypeScript | `.ts` `.mts` `.cts` `.tsx` | ✅ | ✅ | ✅ | ✅ | ✅ |
| bash | `.sh` `.bash` | ✅ | ✅ | — | ✅ | ✅ |
| PowerShell | `.ps1` `.psm1` `.psd1` | ✅ | — | — | — | — |

`all` は言語に依らず動作する（拡張子を問わない生テキスト検索）。`func_name` / `class_name` / `var_name` / `hardcode` は AST 対応言語でのみ評価する。クラスの無い言語（C・Rust・Go・bash）では `class_name` は当たらない。PowerShell は tree-sitter grammar が無いため `all` のみ対象で、他カテゴリは飛ばす。

## 設定（config/ai-harness-banned-words.yml）

```yaml
files:
  - pattern:                  # 複数はリスト（OR）。1 つなら文字列でもよい
      - "src/main/python/**/*.py"
      - "src/test/python/**/*.py"
    all:
      - word: fake
        ignore_case: true
    func_name:
      - word: tmp
    var_name:
      - word: secret
    hardcode:
      - word: localhost

  - pattern: "scripts/**/*.ps1"
    all:
      - word: fake
        ignore_case: true

fire:
  gitignore: true
  exclude:
    - .git
    - node_modules
```

ファイルが `pattern` にマッチしたら（複数マッチは先頭優先）そのエントリの規則を適用する。`fire` は能動スキャン専用の設定で、hook には影響しない（後述）。

`pattern` は 1 エントリに複数書ける。リストにするといずれかに合致すればそのエントリの対象になる（エントリ内 OR）。エントリ間の先頭優先は変わらず、1 ファイルに適用される規則は 1 エントリのまま。空リスト・空要素は設定エラー（フェイルクローズ）。

## 判定フロー

```
1. 設定が使用不可              → deny（フェイルクローズ。エラー内容を提示）
2. pattern にマッチ（先頭優先）→ all を生テキスト照合。AST 対応言語なら名前/値も照合：違反あり→deny / なし→許可
3. どの pattern にもマッチせず → 許可（管理対象外）
```

- **フェイルクローズ**: `files` 未設定／有効エントリなし／`pattern` 未設定・空リスト・空要素／カテゴリが `{word,...}` のリストでない／`word` 未設定／`ignore_case` が真偽でない／カテゴリを 1 つも持たないエントリ、があるとファイル書き込みを **全て deny**。エラー内容は reason に列挙される。
- AST 非対応の言語（PowerShell 等）や拡張子（`.md` 等）でも `all` は評価される。AST カテゴリは対応言語でのみ評価され、非対応では静かに飛ばす（deny しない）。
- テスト等を検査対象外にしたい場合は `pattern` に含めなければよい（3 で許可）。

## 能動スキャン（`ai-harness-main --fire`）

hook は書き込みごとに 1 ファイルを検査する。これに対し `--fire` はプロジェクトの**既存ツリー全体**を一括点検する。`pattern` に合致する全ファイルを検査し、禁止ワードに触れるファイルがあれば **exit 2**（検出）。適用する規則は hook と同じ（複数マッチは先頭優先）。

hook のゲートではないため、exit 2 は書き込みの差し戻しではなく**スキャン結果のレポート**（CI 等で扱えるようコマンドの終了コードへ反映される）。設定が使用不可なら検査対象・禁止ワードを決められないため、hook と同じくフェイルクローズで exit 2。

```yaml
fire:
  gitignore: true
  exclude:
    - .git
    - node_modules
```

- `exclude` … 一致するディレクトリを**部分木ごと**枝刈りし、一致するファイルも走査から外す。`pattern` と同じ glob（`**` / `*` / `?`）。フルパスと各 `/` 区切りサフィックスに照合されるため、名前指定（`node_modules`）・パス指定（`.claude/harness`）・glob（`"**/dist"`）のいずれも書ける。
- `gitignore` … `true` で、git が無視する（未追跡かつ ignore の）ファイル／ディレクトリも走査から外す。各階層の `.gitignore`・否定（`!`）・`core.excludesFile`・`.git/info/exclude` を尊重する（git に問い合わせる）。git 未導入・非リポジトリなら警告して無効化し、スキャンは継続。既定は `false`。
- 走査対象は AST 対応言語に絞らない。`all` は言語非依存に効くため、PowerShell や `.md` でも `pattern` に合致すれば検査する（AST カテゴリのみ対応言語に限定）。
- 読めないファイルは警告ログを出してスキップする（違反として扱わない）。AST 解析に失敗したファイルもエラーログを出して次へ進み、スキャン全体は止めない。
- `fire` を省略すると「除外なし・gitignore 無効」で走査する。

## エンジン

[TreeSitter.DotNet](https://www.nuget.org/packages/TreeSitter.DotNet)（tree-sitter の .NET バインディング）を使用。ネイティブ grammar（`tree-sitter-*.dll`）は host（ai-harness-main）のリリースに同梱され、host が起動時にフルパスで事前ロードして解決する。ai-harness-constants / ai-harness-file-rules / ai-harness-import-rules と同じエンジン。

## ビルドと配置

```sh
dotnet build ai-harness-banned-words/ai-harness-banned-words/ai-harness-banned-words.csproj -c Release

# 配布物は lib の管理 DLL のみ: プラグイン DLL・TreeSitter.dll（マネージド）を lib/ へ。
# .deps.json は不要（host の ALC が lib 直下を直接プローブして TreeSitter.dll を解決する）。
BIN=ai-harness-banned-words/ai-harness-banned-words/bin/Release/net10.0
cp "$BIN/ai-harness-banned-words.dll"  <配置先>/lib/
cp "$BIN/TreeSitter.dll"               <配置先>/lib/
# ネイティブ grammar（tree-sitter-*.dll）はプラグイン側では配置しない（host の runtimes/ を共有）。

cp ai-harness-banned-words/config/ai-harness-banned-words.yml  <プロジェクト>/.claude/harness/config/

# common.yml の tools で有効化してから
<配置先>/ai-harness-main --restart
```

`baselib.dll` は host が共有ロードするため `lib/` に置かない。`common.yml` の `tools` に `- ai-harness-banned-words: true` を追加して有効化する。directory-checker / constants / file-rules / import-rules と同様、有効化時は `ai-harness-banned-words.yml` を必ず同時に置く（設定不備は全 deny）。詳細は `ai-harness-main/docs/plugin-development.md` を参照。

## 構成

```
ai-harness-banned-words/
├── README.md
├── config/
│   └── ai-harness-banned-words.yml   禁止ワードの定義（配置元）
└── ai-harness-banned-words/
    ├── ai-harness-banned-words.csproj
    ├── BannedWordsPlugin.cs          PostToolUse の発火・能動スキャン・判定・reason 生成
    ├── BannedWordsConfig.cs          設定の解釈とバリデーション
    ├── NameCollector.cs              tree-sitter で名前・リテラルを収集
    ├── FireScanner.cs                能動スキャンの走査（exclude / gitignore。他プラグインと同一）
    └── GlobMatcher.cs                ** 対応の glob 一致（他プラグインと同一）
```
