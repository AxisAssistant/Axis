## Summary / 概要

<!-- What this changes and why. Link the issue: "Closes #123". / 何をなぜ変えるか。関連 Issue をリンクしてください。 -->

## Verification / 確認したこと

<!-- Commands you ran, and anything checked against real processes or services (real pipes, a real MCP server, a real local model). List what you could not verify. -->
<!-- 実行したコマンドと、実物（実際のパイプ・MCP サーバー・ローカルモデルなど）で確かめたこと。確かめられなかった点も書いてください。 -->

## Checklist / チェックリスト

- [ ] `dotnet build Axis.sln` and `dotnet run --project tests/Axis.Core.Tests` pass locally / ローカルでビルドとテストが通る
- [ ] Update `docs/IMPLEMENTATION_PLAN.md` if progress, completed scope, remaining work, or verification status changes, and update other affected docs / 進捗、完了範囲、残作業、検証状況が変わる場合は計画書を更新し、関連文書も必要に応じて更新した
- [ ] Human testing was requested where needed, with steps and expected results recorded above / 必要な手動確認を依頼し、手順と期待結果を上に記載した
- [ ] New behavior has tests in `tests/Axis.Core.Tests` / 新しい動作にテストを追加した
- [ ] Every new action is an `ITool` that goes through `ExecutionGateway` / 新しい操作はすべて `ITool` として `ExecutionGateway` を通る
- [ ] No OS-specific code in `Axis.Core` / `Axis.Core` に OS 依存のコードを入れていない
- [ ] `THIRD_PARTY_NOTICES.md` is updated if dependencies changed / 依存パッケージを変えた場合は `THIRD_PARTY_NOTICES.md` を更新した
- [ ] No secrets (API keys, tokens, `.env`) are committed / 秘密情報をコミットしていない

### If this touches `src/Axis.Security/` / `src/Axis.Security/` に触れる場合

- [ ] A maintainer explicitly asked for this change / メンテナーから明示的な指示がある
- [ ] The description explains why, and the risk of any change that loosens a check or lowers a `ToolRisk` / 確認を緩める・`ToolRisk` を下げる変更は、理由とリスクを説明した
- [ ] Tests include cases that must be denied / 拒否されるべきケースのテストを含めた
