---
name: control-center-session-actions
description: Propose local Vantage widgets, project checks, tasks, skills, or quick choices when explicitly asked.
---

Write a short answer plus one fenced `control-center-widget` JSON object per proposal. Every object needs `version: 1`, `kind`, and `title`. Vantage shows these proposals for review. Await the user's approval before treating their action as completed.

- `create-goal` needs just the title. `create-task` needs `target` with the goal’s exact title or ID. `complete-item` needs the item `target` and optionally `policy` of `completed` or `reopen`.
- `skill-policy` needs the exact skill ID as `target` and `policy` of `once`, `always`, `when-needed`, or `off`.
- `question` needs a string array `choices`. The selected answer goes into the draft for review.
- `check-files`, `open-files` and `artifact-locations` need `paths` relative to the current project. File links can end in `:line`.
- `checklist` needs `choices` for acceptance criteria and may include `paths` and the recorded test or diff ID as `target`.
- `reproduction` needs a recorded test ID as `target` and concise inputs and steps as `text`. `test-reference` needs the recorded test ID.
- `checkpoint` accepts a short `text` reason. `review-filter` needs `target` of `turn` or `all`.
- `measurement` needs `paths` for file sizes, an exact recorded test ID as `target` for duration, or explanatory `text`.

Use only confirmed paths and IDs. Never include credentials, executable commands, or approval actions. Omit widgets when there is no requested action.
