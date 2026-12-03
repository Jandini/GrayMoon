#!/bin/sh
# Launcher for the fake AI CLIs of AiCliRunnerTests on Linux and macOS.
# A test links its "claude", "codex" or "agent" to this file and writes its commands to "<link>.body".
# This file is checked in and is never written while tests run. Linux refuses to start a file that any
# process still has open for writing (ETXTBSY, "Text file busy"), and a process forked by a parallel test
# keeps such a handle for a moment. A body file is only read, so it cannot be busy.
exec /bin/sh "$0.body" "$@"
