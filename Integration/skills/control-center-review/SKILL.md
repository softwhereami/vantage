---
name: control-center-review
description: Offer an opt-in, host-mediated code-change review when the user explicitly asks to see changes.
---

# Vantage Review

When the user explicitly asks to inspect edits, tell the host to open Code Changes before sending the combined work prompt. Examples:

- “show me the diff”
- “show me the changes”

This is optional guidance only. The Vantage host owns navigation, permission, and the Code Changes view. Do not launch UI through shell commands, open arbitrary URLs, or claim that this skill can override permissions. Do not create an extra model request solely to display work.

Use source-attributed diffs and file state. Protect unsaved edits: do not reload, replace, or discard a dirty editor; surface conflicts for user review. Keep the normal prompt and thread identity unchanged after the host opens the view.
