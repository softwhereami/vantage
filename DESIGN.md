# Vantage design system

The center pane holds the active conversation, editor or activity log. The left column pairs local time and a recorded event trace with the session index. The right column holds usage, agents and resources. The bottom row of twelve keys opens workspaces, the terminal and the floating monitor. Approvals and pending widgets stay with the conversation.

| Token | Role | Value |
| --- | --- | --- |
| Canvas | Window base | #080D10 |
| Recessed | Transcript and input wells | #0C1419 |
| Panel | Sidebars and menus | #0A1115 |
| Raised | Controls and popups | #142027 |
| Line | Inactive rules and frames | #293B41 |
| FrameLine | Panel boundaries | #42626A |
| Phosphor | Technical headings | #ACD5D8 |
| Ink | Primary text | #DCE8E7 |
| Muted | Secondary labels and paths | #8A9FA3 |
| Accent | Primary actions, active status, and focus marker | #7CC5CC |
| Warning | Attention and approvals | #D9A85E |
| Danger | Failures | #D96C60 |

Use Segoe UI for conversation text and long-form content. Use Consolas for controls, timestamps, event sources, paths and numerical readouts. Keep key faces square with a one-unit edge. ConsoleFrame draws small corner registration marks and omits them in high contrast. The selected tab uses dark text on a cyan key. Tab header styles stay local so readers retain their own text styles.

Under 1000 units wide the inspector opens on demand through Telemetry. Under 690 units high the channel trace yields its space to the session list. The clock pauses while hidden or minimized. The composer keeps its prompt and action row visible, and the widget strip takes space only when it contains visible widgets.

The Vault graph shows the root as a fixed sun. Each top-level folder has its own tilted ring. Square folders and circular notes orbit their parents in 3D. Motion pauses under the pointer, when hidden, and during editing. Windows reduced motion keeps the map still. The loaded-document counts distinguish RAW files, WIKI notes, and curated VAULT notes. Paths and tags are shown when recorded.

Drag with the middle or right mouse button to orbit. Hold Shift while dragging to pan or Ctrl to zoom. The wheel also zooms. Period frames the selection and follows it as it moves. Home resets the camera. Numpad 1, 3 and 7 switch to front, side and top views. Numpad 5 toggles perspective and orthographic projection.

The channel header shows the last recorded model and the elapsed time since this instance observed an active turn. The channel plot groups loaded transcript events into one-minute intervals ending at the latest event. The floating monitor groups the activity feed into five-minute columns. Activity rows distinguish pending attention, errors and known command outcomes. A command without a reported exit code has no inferred outcome. The radial context dial and segmented allowance meters show the amount remaining. The optional turn indicator briefly pulses once and respects Windows reduced-motion settings.

## Consolidation

AGENTS opens in the central workbench. Its overview keeps the parent chat, hierarchy and recorded parent metrics available without subagents. Selecting a child scopes the detail panel to its own records. The telemetry and monitor AGENTS tabs offer direct access to Studio, template creation and execution history, even with an empty roster.

- The event feed is the primary activity surface. Code views use its recorded paths and events.
- Subagents appear beside their main chat. Each observed transcript uses the same conversation view.
- One Vault instance owns browsing, notes and the graph. The Context module owns attachments.
- Terminal, event detail and diagnostics share the bottom dock. Usage stays beside the chat.
