# Optional local session registration

This integration is optional. Normal session discovery works without it. The hook records only the session ID, working directory and observation time locally. It does not submit a prompt or contact a network service.

## Manual installation

1. Review `register-session.ps1` and `hooks.example.json`. Copy the script to a stable, user-owned directory. The hook uses Windows PowerShell without profiles and respects the configured execution policy. If scripts are restricted, leave this optional hook disabled.
2. Find your Codex home using `CODEX_HOME`, or use `%USERPROFILE%\.codex` when it is unset. Inspect both `hooks.json` and `config.toml` first. If either already defines hooks, stop and review the existing configuration with its owner. Preserve existing hooks and avoid registering the same command twice. Managed policies may also restrict hooks.
3. When there are no conflicting definitions, copy the example to the Codex home as `hooks.json`. Replace the placeholder with the script's absolute path, escaping backslashes and quotes for JSON. Do not overwrite an existing file. Keep the command quoted when the path contains spaces.
4. Open `/hooks` in Codex, review the command and trust it if appropriate. New or changed hooks require review. Start or resume a session and check the registration directory.

The directory is `%LOCALAPPDATA%\CodexControlCenter\registrations`. Each GUID-named JSON file contains `threadId`, `cwd` and `observedAtUtc`. The helper keeps up to 256 recent JSON records. A failed registration does not interrupt Codex. The directory contains local project paths, so restrict access appropriately.

For removal, remove only this hook from your configuration after reviewing it. Delete the copied script and optional registration records when no longer needed. The optional `skills/control-center` folder can be copied into your Codex skills directory for manual guidance. It does not register sessions or run the helper.

The optional `skills/codex-control-center-vault` folder provides a narrow, read-only Vault lookup workflow for Control Center (with optional Obsidian). It defaults to `%LOCALAPPDATA%\CodexControlCenter\Vault` only when the app has not supplied a selected root, never installs Obsidian skills or changes global configuration, and routes edits through the app so private Vault markers and linked snapshots remain intact. It is intentionally separate from the broader [Obsidian Skills package](https://github.com/obsidianmd/obsidian-skills), whose documented components include Obsidian Markdown, Bases, Canvas, CLI, and Headless Sync.

## Verification

The hook shape was checked against the [Codex hooks documentation](https://developers.openai.com/codex/hooks/) and the [0.178.0-alpha.5 hook schema](https://github.com/openai/codex/blob/rust-v0.178.0-alpha.5/codex-rs/hooks/src/schema.rs). Synthetic events were tested with Windows PowerShell against an isolated temporary directory. Live hook discovery, trust and end-to-end execution have not been tested.
