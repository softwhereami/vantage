# Vantage

A Windows desktop app for inspecting local Codex sessions and explicitly controlling a selected session. Open **Vantage** from the Start menu. Minimized startup at Windows sign-in is opt-in. Use the tray menu to restore or exit.

[Download Vantage 0.6.20 for Windows x64](https://github.com/softwhereami/vantage/releases/tag/v0.6.20)

Extract the portable ZIP, exit any previous tray instance and open **CodexControlCenter.App.exe**. This preview is unsigned. Install the Microsoft Edge WebView2 Runtime for the embedded editor, terminal and browser. See [the checklist](ROADMAP.md) for verification and limitations.

## Vantage 0.6.20 · preview

- **PANES → Party · host or join** starts offline. On the host PC choose a private LAN or VPN IPv4 address, confirm hosting and send the one-use invite privately. The default 127.0.0.1 is for the same PC. The guest pastes the code and confirms **Join** within five minutes. Use the same build on both PCs. Both sides can chat. For reading, the recipient checks **Accept shared reading** and the sender uses **Review & share text**. Each direction is independent. **Revoke reading** clears the remote reading view. Copies already made cannot be recalled. **Leave** ends the connection. The build comparison uses reported versions and hashes. Only connect to people you trust.
- **PANES → Connect account panes** in both account windows, then **Connect** and **Share current chat** for each conversation you choose. In the receiving window choose **Refresh**, a conversation and **Show in pane**. Up to three shared conversations expose recent text and status to local processes running under your Windows user. Disconnect to revoke sharing. A prompt queued for another account requires review there.
- **QUEUE** stores protected per-chat prompts. Edit, reorder or append to the current draft before sending. **Ctrl+K → Jimmy** prepares a task from your draft or selected context. Copy it into ChatGPT Dot, paste the reply with its task ID and review the queued text. The ID matches tasks only. It cannot authenticate the sender.
- Restore detached tools with a saved layout. Review browser clicks or scrolling for one target at a time. Use **Recover tab** to recreate a browser view. Unsaved page state may be lost.
- Choose an unfinished goal or task in **Carry-over** to add its current status to the notes. Check staged agent assignments against local task prerequisites. Inspect reported output paths and stale results after project commands. Review Vault merges in batches. Vantage checks the video content again when reviewing a selection.
- See [offline signed updates](SIGNED-UPDATES.md) for the verification and rollback workflow. This preview is unsigned. Updating from 0.6.19 requires a manual installation.

## Vantage 0.6.19 · local preview

- Pending child questions wait for a unique recorded parent chain. Switching between connected chats preserves separate answers. Losing the selected child's parent chain clears that answer and requires a fresh review.
- Vault activity lists each distinct in-Vault path from completed multi-file changes, including paths beyond the text preview. The index upgrades when logs are next imported. Large histories may take longer on first use.
- In **File checkpoints**, choose a changed file, compare it and review the restore. Use **Refresh** after an outside edit. Finish active work, save edits and close the target in the editor first. If a replacement races with another writer, check the target and the reported local `.recovery` file before proceeding. This file is ordinary project data and may contain private text. Keep it out of source control.

## Vantage 0.6.18 · preview

Use **PANES → 1 pane · single chat** for one conversation or select up to four. Studio and the execution map include nested agents when a unique recorded parent chain leads to the selected chat. Nested tools remain separate from the parent conversation.

After a lost acknowledgment, inspect the original transcript. Disconnect an uncertain connection first if needed. Then choose **Ctrl+K → Review uncertain delivery** to clear that chat’s warning deliberately. Clearing it never resends the draft. Pending rollover text is protected for the Windows user on save and reviewed again before reuse. Finish any pending handoff before starting an older build.

The Vault learning editor requires fresh confirmation after changes to a durable lesson. Checkpoint restore offers before and after excerpts, checks both hashes and saves a recovery checkpoint for the selected file.

## Vantage 0.6.17 · local preview

Choose **PANES → 1 pane · single chat** for one full-width conversation. The same choice is available in **Settings → Conversation → Conversation panes** and **Ctrl+K**. Choose two, three or four to show other chats again. A new account starts with two slots. Saved choices take precedence, even when made before selecting a chat. Switching layouts preserves the active draft and never sends a message.

**Ctrl+K → Project preset and tasks** can capture the current dock arrangement, visible project chats and split sizes. Click Save to keep it. Restore is manual and keeps your current recipient. Closing the task dialog stops a running build or test. **Studio → Assign tasks** stages one reviewed set of instructions for the selected draft. The actual runtime decides what runs. Review the extra allowance before sending.

On the video timeline, drag the two ends of the highlighted interval or use arrow keys, Home and End. Matching ends designate one timestamp. Review the still image separately. The Vault activity panel lists observed operations with available source paths. Skill installation now asks for review of included files, Windows user scope and checksums. A checksum identifies content. It cannot verify a publisher.

Protected local evidence is optional. In Settings, enable the in-memory session index, then select a retention period and restart. This stores a limited Windows-protected copy of recent local evidence. Use the command palette to explicitly copy eligible recent summaries from the old index. Existing SQLite history remains on disk.

## Vantage 0.6.16 · local preview

Use **OPS** for the selected chat’s recorded operations, tools, observed reads and submission receipts. **PANES** sets up to four local conversations. The cyan target owns the only composer. Accounts remain separate. Right-click a widget to pin it. **Ctrl+K** opens project presets, recorded evidence and the Jimmy manual handoff. The browser uses a separate WebView2 directory per account and chat. Its live tab is manual. Firefox MCP snapshots remain separate.

The in-memory index option takes effect on restart. Existing SQLite data stays on disk, as do annotations and bookmarks. Index-only entries from other runs are unavailable until persistent mode is restored. Windows may page memory to disk. Keeping the previous portable version provides a local fallback. Save new drafts before rolling back.

Party uses a direct connection between two PCs. There is no hosted relay, automatic update feed or authenticated Dot messaging. See ROADMAP.md for verification and remaining work.

## Vantage 0.6.15

The executable and local profile directories keep their existing CodexControlCenter names. Exit the previous tray instance before opening a portable build. Local monitoring uses no model turns. The app requests the available model list at startup and refreshes account limits every five minutes. The context dial uses recorded token counts.

Choose **Default project access** in Settings. Explicit chat choices take precedence. Full access still prompts for confirmation. Model and effort choices are saved per chat. New chats use the project preset or runtime default, with optional last-used inheritance. Use **Attach files** or drop or paste local files in the composer. Text attachments, drafts, image references and choices use Windows per-user encrypted resume storage. Embedded Windows PowerShell starts without profiles and respects system policy.

**Image regions** are optional. Select a draft thumbnail, drag to mark a region and save it. Review the original-pixel coordinates, normalized bounds and notes with the message. Video references include the interval and optional static rectangles. Attach a reviewed still separately for visual input. The original video stays local.

**Pending** opens questions and approvals from owned connections. Use Back and Next to review a question set before submitting. The reply goes to the original request. Secret entries are masked during review. The filesystem strip has independent navigation. Turn Follow on to return to the active project.

Follow [the delivery checklist](ROADMAP.md) for work beyond this build.

## Use

- **Account 1** uses your regular Codex profile. Open **Account 2** from the account menu to sign into a different ChatGPT account and work in both windows at once. Account 2 has its own Codex home, history, and drafts. Codex manages each login and Vantage checks that the login survived in a fresh Codex process. Use **Sign in with a device code** in a private browser window to choose a different account if your regular browser keeps selecting the first one. If sign-in is needed, your draft stays in the composer.
- **Ctrl+Shift+F12** puts Account 1 on the left and Account 2 on the right of the current display when both windows fit. To hand off text, select it in a chat and right-click **Add selection to handoff inbox…**. In the receiving account, use **Context → Handoff inbox**, preview the excerpt, and choose a destination chat. **Add to draft** preserves existing draft text. The encrypted inbox is local and never sends a prompt.
- **Chat attachments** use the built-in editor or media viewer when supported. Other local files reveal in File Explorer. Right-click any local attachment to reveal it there directly.
- **Chats** shows pinned chats, your named projects, and Recents. Drag a chat to Pinned or a project, or right-click to move it. **Import Codex projects…** uses Codex’s project assignments where available. Matching by folder is optional. Click a project name for its overview. **View more** reveals older chats. Long conversations display up to 60 messages and actions at a time, with buttons to page through loaded history. Pending approvals and completed subagents appear above the composer. Open the completion menu to dismiss one or all.
- **Files** opens the built-in Monaco editor. Say “show me what you’re working on” or “follow your edits” to follow recorded changes. Use “show me the diff” to open Code Changes. A standalone view request runs locally. A request attached to a work prompt follows that turn in the editor. **Controlled Follow** stays in the chosen pane when the turn ends. Turn it off early to stop following. Choose a project folder or use the selected session’s recorded folder. Folder overrides are saved per chat. Choose a folder or use **F2** in the project tree to rename a file or folder. Folder switches and observed renames go with the next message for that chat. Follow recorded changes while the editor is visible, or open a file from the chat or Code changes. Local edits retain conflict checks and encrypted recovery.
- **Agent Studio** creates reusable templates. Check the templates you want and choose **Apply to next message**. Their instructions travel with your next submitted task. Codex controls actual delegation and permissions. Agent Studio shows observed agents’ recorded status and last activity and lets you save an observed agent as a template. The **Subagents** inspector opens a child’s recorded activity in a read-only transcript.
- **Vault** is one local folder. Select the root or a branch, then choose **New branch**, **New note**, or **Import file**. Use the tree to navigate or right-drag the graph to rotate. Select a Markdown file to read it or choose **View source**. Select an image to preview it and click for full size. Select a video and choose **Play**. Playback depends on Windows codec support. Supported files and models can also open in their associated Windows app when that action is offered. Use **Export** to create a ZIP or publish a selection to a private GitHub repo through the Vault’s separate sign-in. After upload verification, you can explicitly keep only a local link. Linked snapshots are read-only. Use **Merge ZIP** to combine Vaults, and **Undo** for recent Vault edits and merges. Matching content stays in place. Review conflicting paths or matching note titles before applying.
- **Resources** in the chat inspector shows quick plugin and skill policies. Open the full list to install skills from a GitHub repository, local ZIP, or loose skill directory. Vantage defaults to off and applies policies through the connected runtime where supported. Use **View all skills → Install Vault skill** for bounded local Vault searches and note guidance. Installing copies the skill to your user skills directory. Choose when it runs from its resource menu. The optional **Install workspace skills** action installs Follow and Review guidance. A matching prompt attaches that guidance when its resource policy is **When needed**. Quick Skills ranks successful skill attachments recorded after this update, with an alphabetical fallback.
- **Browser** opens a manual chat-specific WebView2 profile. The fallback tab uses the selected chat’s Firefox MCP view. When the chat exposes the relevant tools, you can navigate and refresh the shared screenshot, copy element IDs from **Snapshot**, and click or fill those elements. Use **Open externally** to open the entered address in Windows. **Virtual machine** links to Codex Cloud when the chat’s desktop is unavailable through the local API.
- **Source control** groups Git and GitHub with recorded Codex edits. Chat edit cards list files and the reported patch line counts. **View changes** opens the recorded edit in the review pane. Press **J** or **K** to move between edits while keeping the diff open. **Undo…** opens a preview for a complete, matching text patch in an existing file.
- **Since I last looked** collects recorded edits, test results and approval activity for the selected chat. **Mark reviewed** advances through the displayed page. Project headings open a resume card for the last chat, its encrypted local draft, last editor location and pending approvals. **Session → Choose what carries over** controls the notes, editor location and short message excerpts included when a chat rolls over.
- **Tests** shows recorded test results and later known project edits. **Review local rerun** supports an exactly recorded, plain `dotnet test` invocation with an optional relative project or solution path. Other commands are available to copy. Diff review includes **Previous** and **Next** hunk controls. Checkpoints can compare a saved text file with disk before a file-by-file restore.
- **Session widgets** can be added or edited above the composer. Install the bundled **Session Actions** skill from workspace skills to ask Codex for typed proposals. The app reviews each proposal before it can change local goals or skill policies, fill a draft, display project files, compare sizes or local test durations, or offer a safe test replay. The widget controls and local history checks use zero AI requests.
- **Terminal** opens one embedded shell on first use. Choose or drop a file or folder to replace that shell and set its working directory. **Cancel** stops the shell.
- **Settings** controls Windows startup, session auto-connect, resource refresh and optional motion. **Live Monitor** shows current activity, subagent transcripts and usage. Enable **Continue long chats in a fresh context** to keep one local transcript as Codex opens a fresh thread on your next send at 85% reported context. The new thread receives a short recent excerpt and your message, so earlier details may need to be reattached.
- **Ctrl+P** opens files and chats. Use `note:` for Vault notes or `agent:` for observed subagents. **Ctrl+Shift+P** shows commands. Use **Ctrl+Alt+Space** or the microphone to start local dictation, then finish it to add text to the original draft. The microphone menu selects a language and the speech engine. Automatic uses compatible whisper.cpp files from `%LOCALAPPDATA%\CodexControlCenter\whisper` when present.

Passive monitoring sends zero AI turns. **Ask on the side**, **Agent choose this** and **Agent choose all** are explicit model actions. They use a small available model and require a Codex version that confirms the tool-free mode. Vault choices remain editable before Apply. Review Vault archives before sharing because they contain the files you export. Usage cards separate account observations from recorded session context. Opening a file, scanning resources, or viewing a child transcript requires no model request. Export redaction is best-effort, so review files before sharing.

## Requirements

Use 64-bit Windows with the Microsoft Edge WebView2 Runtime for the editor and embedded terminal. A minimized startup passed on Windows 10 Pro 22H2 (build 19045). This edition is outside the current official .NET 10 support matrix. The published build includes the .NET runtime. Interactive control requires Codex. The Git panel uses Git, and GitHub login and activity use GitHub CLI.

## Publish

Install the .NET 10 SDK, then run PowerShell from this directory.

```powershell
./publish.ps1
```

The script publishes a self-contained `win-x64` folder to `artifacts/Vantage-0.6.20-win-x64` with the bundled editor and terminal assets. Run `CodexControlCenter.App.exe` from the portable folder or use `./install.ps1` for a per-user installation with a Start menu shortcut. Use -Startup to opt into sign-in startup, or -DesktopShortcut to create a desktop shortcut. To uninstall, exit from the tray and run the installed `uninstall.ps1`. Your local data remains after uninstall.

After publishing, run `./.agents/skills/control-center-release/scripts/New-PortableZip.ps1` in PowerShell 7 to verify the app version, package only approved files and compare a fresh extraction against source hashes.

With the installed app closed, `./install.ps1 -Update` updates the existing location and retains the old binaries for rollback. The portable and installed builds share a single-instance lock.

Editor assets are checked in under `CodexControlCenter.App/EditorWeb`. To rebuild them after editor source changes, run `npm ci` and `npm run build` from `EditorAssets` before publishing.

## Local data and accounts

Session records are read from `CODEX_HOME` when set, or `~/.codex` by default. The local SQLite index and diagnostics live under `%LOCALAPPDATA%\CodexControlCenter`. The index is unencrypted and can contain conversation text, source diffs, and tool output. Close the app before copying or backing up the database. Editor recovery files in the same directory are encrypted with Windows user protection.

The optional separate GitHub CLI profile isolates Vantage source control configuration and removes inherited token overrides from its CLI processes. This does not isolate the system credential manager. With this option off, sign-in and account switching use your normal GitHub CLI configuration. Switching changes the active account for github.com across projects using that CLI configuration. Enabling Git credentials changes Git's credential helper configuration. **Refresh GitHub activity** reads pull requests, issues, and workflow runs for the selected repository's GitHub origin. Git commit authorship is separate from GitHub authentication.

## Compatibility

| Source | Available | Limits |
| --- | --- | --- |
| Native and compressed Codex logs | Local discovery, recorded history, usage, confirmed patch and agent events | Coverage varies by version and source. Filesystem updates cannot identify the author. |
| App-server over stdio | Explicit create/resume, text turns, streaming, steering, interrupt, model list, supported approvals and usage | Concurrent Vantage turns across different chats. Child activity is read-only, and another client's writer lock can keep a chat view-only. |
| Git and GitHub CLI | Local repository status and Git actions, browser authentication, account switching, on-demand GitHub activity | GitHub authentication is host-wide. Git state cannot attribute every operation to a session. |
| SessionStart hook and optional skill | Local registration templates in [Integration](Integration/README.md) | Hook trust and live invocation need verification. Setup is opt-in. |
| WSL and cloud | Separate WSL shell if installed | No direct WSL or cloud session adapter in this build. |

The last local smoke tests covered history import, account usage metadata, and app-server initialization without a model turn. Live prompts, GitHub sign-in, remote Git mutations, and end-to-end voice capture are still open. See the [checklist](ROADMAP.md) for work remaining.

Protocol references include the [Codex app-server guide](https://developers.openai.com/codex/app-server) and the [writer lock in Codex 0.178.0-alpha.5](https://github.com/openai/codex/blob/rust-v0.178.0-alpha.5/codex-rs/thread-store/src/local/live_writer.rs#L92-L98).

## Development

```powershell
dotnet restore CodexControlCenter.slnx --locked-mode
dotnet build CodexControlCenter.slnx --no-restore
dotnet test CodexControlCenter.slnx
dotnet run --project Verification/ImageSmoke
dotnet run --project Verification/WorkspaceSmoke
dotnet run --project CodexControlCenter.App
```

WPF owns the workspace and tray. Core modules handle rollout parsing, SQLite history, app-server requests, Git and GitHub, editor safety, and export. WebView2 starts when the editor or terminal is opened. Development launches do not register Windows startup.

For a fresh local source copy, use `./Stage-VantageSource.ps1 -Destination <new-folder>` in PowerShell 7. The staged set excludes local state, screenshots, cached dependencies and history. Review it before publication.


