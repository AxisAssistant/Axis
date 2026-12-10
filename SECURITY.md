# Security Policy

Axis is a local-first assistant that can act on the user's PC. Every action is meant to pass through one permission gateway (`ExecutionGateway`), so a way around that gateway is the most serious kind of bug in this project.

日本語の説明は下にあります。

## Supported versions

Axis has no releases yet. Only the latest commit on `main` is supported; fixes are not backported.

## Reporting a vulnerability

**Please do not open a public issue or pull request for a vulnerability.**

Report it privately through GitHub: open the [Security tab](https://github.com/AxisAssistant/Axis/security) and choose **Report a vulnerability**. Reports written in English or Japanese are both fine.

Please include:

- what an attacker can do, and what they need to start (for example a web page the assistant reads, a plugin, or a local user account)
- steps to reproduce, or a proof of concept
- the commit you tested, your OS, and the local model you used

## What to expect

Axis is maintained by a small team in their spare time, so these are goals, not guarantees.

- We aim to reply within 7 days.
- We will tell you whether we accept the report and how we plan to fix it.
- We will credit you in the fix unless you ask us not to.
- Please give us a reasonable time to fix the problem before you publish details.

## In scope

- Running a tool or plugin action without going through `ExecutionGateway`, or skipping a confirmation the policy requires
- Getting a lower risk classification than the action deserves (for example a destructive action treated as read-only)
- Untrusted content (web pages, news articles, files, tool output, plugin output) overriding the user's instructions or the permission policy
- Forging or altering the confirmation shown to the user
- Reading files outside the configured roots, or following links out of them
- Making Axis send conversation text to a non-loopback model endpoint or search endpoint
- A plugin escaping the limits it was started with
- Other local users reading or changing Axis data (`memory.db`, `tasks.db`)

## Out of scope

- Attacks that need administrator or root access, or the user's own account, on the same machine
- What the local model says, when no action follows from it (wrong or misleading answers are bugs, not vulnerabilities)
- Search terms reaching the upstream engines that the user's own SearXNG instance is configured to use (this is documented in the README)
- Vulnerabilities in Ollama, SearXNG, Docker, or .NET themselves; please report those to their projects. A way Axis uses them unsafely is in scope.
- Linux-only problems that are not exploitable: Linux support is deferred, and these can go in a normal issue

---

## セキュリティポリシー（日本語）

Axis はユーザーの PC を操作できるアシスタントで、すべての操作は権限ゲートウェイ（`ExecutionGateway`）を通る設計です。このゲートウェイを迂回できる問題が、このプロジェクトでいちばん重大な不具合です。

### 対応する版

リリースはまだありません。対応するのは `main` の最新のコミットだけです。

### 報告のしかた

**脆弱性は、公開の Issue や Pull Request に書かないでください。**

GitHub の非公開の窓口から報告してください。[Security タブ](https://github.com/AxisAssistant/Axis/security)を開き、**Report a vulnerability** を選びます。日本語でも英語でも構いません。

次の内容を書いてください。

- 攻撃者に何ができるか、そのために何が必要か（アシスタントが読む Web ページ、プラグイン、PC 上の別のユーザーなど）
- 再現手順、または実証コード
- 試したコミット、OS、使ったローカルモデル

### 報告のあと

少人数が空き時間で開発しているため、次は目標であり、保証ではありません。

- 7 日以内に返信するよう努めます。
- 報告を受け入れるかどうかと、直し方の方針を伝えます。
- 希望しない場合を除き、修正の中で報告者の名前を載せます。
- 詳細を公開する前に、修正のための時間をください。

### 対象

- `ExecutionGateway` を通らずにツールやプラグインの操作を実行できる、または必要な確認を省ける
- 操作の危険度が実際より低く分類される（破壊的な操作が読み取り専用として扱われるなど）
- 信頼できない内容（Web ページ、ニュース記事、ファイル、ツールやプラグインの出力）が、ユーザーの指示や権限の判定を上書きできる
- ユーザーに見せる確認の内容を偽装できる、または書き換えられる
- 設定した読み取りルートの外のファイルを読める、またはリンクをたどって外に出られる
- 会話の内容を、ループバック以外のモデルや検索の接続先へ送らせることができる
- プラグインが、起動時に与えた制限の外に出られる
- PC 上の別のユーザーが Axis のデータ（`memory.db`、`tasks.db`）を読める、または書き換えられる

### 対象外

- 同じ PC の管理者権限、またはユーザー本人のアカウントが必要な攻撃
- ローカルモデルの発言のうち、操作につながらないもの（誤った回答は不具合であり、脆弱性ではありません）
- 検索語が、ユーザー自身の SearXNG に設定された検索エンジンへ送られること（README に記載しています）
- Ollama、SearXNG、Docker、.NET 自体の脆弱性（それぞれのプロジェクトへ報告してください。Axis の使い方が安全でない場合は対象です）
- 悪用できない Linux だけの問題（Linux への対応は保留中です。通常の Issue で構いません）
