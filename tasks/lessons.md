# Lessons

- 2026-12-10: An agent's screenshot harness (UiShots.exe) had no `[STAThread]`, so Settings' Files pane (`AllowDrop = true`) threw ThreadStateException and the stock .NET "Unhandled exception" dialog popped up on the user's screen. Rule: every agent brief that builds an exe creating WinForms windows must require `[STAThread]` on Main, `SetUnhandledExceptionMode(CatchException)` and handlers that log and exit, so nothing can appear on the user's screen.
