# One action to share Workspace settings

Status: proposal, 2026-12-22, not approved. The AI agents tab already works this way: one switch, for this computer.

## Problem

Lock and CodeGraph each have a value for this computer and one for the team, with their own words and buttons ("For the
team:", "Save for the team", "Use shared"). People do not know which one they change.

## Proposal

1. Every setting in Edit Workspace is one switch, and it is always for this computer. No team wording beside it.
2. One action, "Share these settings...", in one place in Edit Workspace, writes this computer's Lock and CodeGraph choices
   to `graymoon.json` after showing what changes. It replaces all the team buttons.
3. A shared value applies on a computer until the person changes that setting there, as today.
