# Terminal Sessions: Interactive Shell vs Agent Execution

## Problem

`TerminalService` used to be a singleton that owned **one** shell process and one output
buffer. Both the interactive terminal UI and agent automation injected that same instance,
so they shared stdin, cwd, environment, aliases, and output. That caused three recurring
problems:

1. **Profile contamination** — a user's PowerShell profile could write errors into agent
   command output, and the failure detector attributed them to the command.
2. **Output interleaving** — a user typing in the terminal could corrupt the agent's
   `beforeLen`/marker-based output capture.
3. **Head-of-line blocking** — a long-running `node server.js` occupied the shell's stdin,
   so later commands (and cleanup) had to work around a blocked shell.

The singleton existed because controllers are transient while the interactive shell must
persist across HTTP requests. Agent automation never needed that persistent shell; it needs
**command execution with captured output**.

## Design

`TerminalService` is now a manager over two isolated execution surfaces:

| Surface | Class | Lifetime | Profile | State |
|---|---|---|---|---|
| Interactive terminal | `TerminalSession` | Persistent shell, one per app | Enabled (`StartInteractive`) | Shared with the terminal UI only |
| Agent automation | `AgentTerminalSession` | One hermetic process per command | Disabled (`-NoProfile`) | No shared stdin/buffer/cwd/env |

The two surfaces share only:

- the **UI transcript** (`ReadTranscriptLastLines`), so the terminal panel still shows
  agent activity without sharing execution state;
- the **approval policy** (`RequireApprovalAsync`), so terminal approval settings apply to
  both interactive and agent commands.

### Agent command execution

`AgentTerminalSession.RunAsync`:

- spawns `powershell.exe -NoProfile -NonInteractive -EncodedCommand …` on Windows or
  `/bin/bash -c …` elsewhere;
- sets an explicit working directory and applies `EnvironmentOverrides` (a `null` value
  removes the variable);
- captures stdout/stderr, streams it to the UI transcript, and returns an
  `AgentCommandResult` with output, exit code, timeout, and background status;
- backgrounds long-running server commands once output settles (server-like commands after
  ~2s, other commands after ~30s), tracking the process so it can be killed on shutdown;
- kills the process tree on cancellation and rethrows `OperationCanceledException`, so
  cancellation semantics match the rest of the pipeline.

Because each command is its own process, completion is a real process exit (or a
backgrounded server), not a marker echoed through a shared shell. The old marker and
output-stabilization polling in `RunMarkerCommandWithRetryAsync` /
`CaptureTerminalOutputAsync` are gone.

### Compatibility surface

`TerminalService` keeps the interactive API (`Start`, `StartInteractive`, `SendCommandAsync`,
`WriteStdinAsync`, `ReadAll`, `ReadLastLines`, approvals) for `TerminalController` and
existing callers. Agent code uses:

- `RunAgentCommandAsync(command, cwd, ct, timeout?)`
- `AgentLastOutput` / `AgentTranscript`
- `AgentShellName`
- `AgentEnvironment`
- `WriteToAgentBackgroundAsync` (best-effort stdin for a backgrounded command)

## Tests

`TerminalSessionIsolationTests` locks the split:

- hermetic echo returns output and exit code;
- environment overrides apply and can remove inherited variables;
- agent and interactive buffers are isolated;
- the UI transcript tees both.

The existing pipeline suites (`ToolSelectionEvalTests`,
`WebTaskInterleavedPipelineIntegrationTests`, server-start recovery tests) exercise the
per-command runner end-to-end, including EADDRINUSE/missing-PORT recovery.

## Known limits / future work

- Agent background processes live until app shutdown (or are killed out-of-band by port in
  tests). A future change can associate them with a card/run and clean them up on stop.
- `RunSmartBuildCheck`'s `ask_user` path can only write to a still-running background
  process; a command that exits before the user answers cannot receive stdin. A future
  interactive-command handle could cover that case.
- The agent surface is one `AgentTerminalSession` per app. If per-run isolation of
  background processes becomes necessary, the manager can key sessions by card/run.