# CodeGraph CLI: a Workspace can decide which program runs

Status: open. Found while building Branch Activity, written 2026-12-25. Shown with harmless marker programs and the same way of starting the `codegraph.cmd` shim, not with `CodeGraphCli` itself. A test against the class is the first step.

## What is wrong

`src/GrayMoon.Worker/Services/CodeGraphCli.cs` finds `codegraph.cmd` on PATH (line 72) and starts it with the Workspace folder as working directory and as an argument. The npm shim runs in `cmd.exe`.

1. **A `node.exe` in the Workspace folder runs in place of the installed one.** `cmd.exe` looks in the current folder before PATH when the shim calls `node`.
2. **A Workspace path that contains `&` runs a program.** `cmd.exe` splits the command line there and starts a program that has the name of the rest of the path.

Somebody who can put a file into a repository that a person clones can so run code with the rights of the Worker. The Workspace needs CodeGraph switched on.

## Direction

Do not go through `cmd.exe`: start the real program behind the shim with an `ArgumentList` and a full path. The variable `NoDefaultCurrentDirectoryInExePath` closes point 1 only, so it is not the fix. Look at the same time at the AI CLIs, which `AiCliRunner` also finds as `.cmd` files; they were not tested.

## Tests

A `node.exe` marker in the Workspace folder is not started; a Workspace path with `&`, a space and a caret reaches CodeGraph unchanged.
