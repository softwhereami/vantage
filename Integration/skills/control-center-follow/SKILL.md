---
name: control-center-follow
description: Offer an opt-in, host-mediated view of current work when the user explicitly asks to follow edits.
---

# Vantage Follow

When the user explicitly asks to see ongoing work, tell the host to honor a navigation intent before sending the combined work prompt. Examples:

- “show me what you’re working on”
- “follow your edits”

This is optional guidance. The Vantage host owns navigation, permission, and the Follow changes view. Do not launch UI through shell commands, open arbitrary URLs, or claim this skill can override permissions. Do not create an extra model request solely to display work.

Use source-attributed activity and file data. Protect unsaved edits: do not reload, replace, or discard a dirty editor; surface conflicts for user review. Keep the normal prompt and thread identity unchanged after the host opens the view.
