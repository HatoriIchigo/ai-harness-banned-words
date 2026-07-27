---
paths:
  - .claude/harness/config/ai-harness-banned-words.yml
---

## 概要

ai-harness-banned-words は書き込み系ツール（Write / Edit / MultiEdit）の `PostToolUse` で発火し、
書き込んだファイルが `pattern` にマッチしたら（先頭優先）禁止ワードを検査して deny（exit 2）する。
`all` は生テキスト部分一致（全言語対象）、他カテゴリは tree-sitter の AST 解析
（C/C++・Java・Python・Rust・Go・TypeScript・bash 対応。PowerShell は `all` のみ）。
`pattern` は複数書ける（リストにするといずれかに合致で対象＝OR）。1 つなら文字列でよい。

- `all` … ファイル内のどこにあっても弾く（コメント・文字列・コード。生テキスト部分一致）
- `func_name` / `class_name` / `var_name` … 関数/メソッド名・クラス相当名・変数名に含めない（AST）
- `hardcode` … ハードコード値（文字列/数値リテラル）に含めない（AST）

各語は `{ word, ignore_case }`（`ignore_case` は省略時 false＝区別する）。一致は部分一致。
クラスの無い言語（C・Rust・Go・bash）では class_name は当たらない。
設定不正／有効エントリ無し／`pattern` が空リスト・空要素はファイル書き込みを全 deny（フェイルクローズ）。

## 設定ファイル

`.claude/harness/config/ai-harness-banned-words.yml`

```yaml
files:
  - pattern:                # 複数はリスト（OR）。1 つなら文字列でもよい
      - "src/main/python/**/*.py"
      - "src/test/python/**/*.py"
    all:                    # 生テキスト部分一致（全言語対象）
      - word: fake
        ignore_case: true   # Fake / FAKE も弾く
      - word: mock          # ignore_case 省略＝区別する
    func_name:              # 関数/メソッド名（AST 対応言語のみ）
      - word: tmp
    class_name:             # クラス相当名（AST 対応言語のみ）
      - word: Temp
    var_name:               # 変数名（AST 対応言語のみ）
      - word: secret
    hardcode:               # ハードコード値（AST 対応言語のみ）
      - word: localhost
      - word: "127.0.0.1"
  - pattern: "scripts/**/*.ps1"
    all:                    # PowerShell は grammar が無いため all のみ
      - word: fake
        ignore_case: true
```
