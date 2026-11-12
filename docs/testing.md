# Testing

This document defines test organization, runner behavior, and test-process ownership.
[AGENTS.md](../AGENTS.md#build-test-and-run) owns required checks and build commands.
[Client acceptance](client-acceptance.md) owns terminal journeys and human acceptance;
[Evaluation](evaluation.md) owns task-quality comparisons.

## Test kinds and execution

| test kind | scope |
|---|---|
| `unit` | fast and CI-suitable; App tests may use temporary files, environment variables, and local process state |
| `integration` | real filesystem, process, or local HTTP behavior |
| `e2e` | fully wired Runtime with a scripted or fake model adapter |
| `live` | separately authorized real-provider checks; none belong to the ordinary suite |

Keep test projects in the solution's `tests/` folder; the build discovers them through `galatea.slnx`.
Every test must have exactly one kind in its ancestor list labels: `unit`, `integration`, `e2e`, or `live`.
Use a dedicated kind label or a slash- or dot-separated label such as `workspace/integration`.
The shared runner rejects missing kinds, conflicting kinds, empty suites, and focused tests before discovery or execution.

Test projects run one at a time, with four Expecto workers per project.
Use native task or async test bodies for operations that return tasks.
Await gates, deadlines, and cleanup so shared thread-pool workers remain available for application continuations.
The runner does not wrap synchronous cases in dedicated threads.
Synchronous filesystem and Git setup, and deliberately blocked I/O fixtures, retain their concrete resource owners.
Only the test-process entry point bridges the asynchronous avatar worker to its integer exit code.

Keep independent tests parallel.
Use `testSequenced` for tests that change process-wide state read by other tests, including inherited environment variables.
Use `testSequencedGroup` when only tests sharing a named resource need serialization.
Restore changed state in `finally` blocks.

Pass `--sequenced` to a test executable when investigating concurrency failures.
Pass `--parallel-workers N` to override its worker count.
Build targets read validated kinds through `--list-test-kinds` once and skip project-kind pairs without tests.
Each test run prints counts and elapsed time.

Build targets save per-test timings and results to `artifacts/test-results/<project>-<kind>.xml`.
They stream stdout and stderr into `<project>-<kind>.log`, including partial lines.
Failed runs print their captured output and log path.
Discovery has a 30-second deadline; each suite has a 10-minute deadline.

Each command runs under a dedicated process owner.
Command exit or timeout stops owned descendants and retains the existing log.
Linux uses the [existing process owner](sandbox.md#host-side-adapters), including its kernel and procfs requirements.
Windows uses a Job Object; macOS uses an isolated process group.
On macOS, fixtures must not create another session or leave that group.

Git setup fixtures use `tests/GitFixture.fs`.
The helper isolates inherited Git environment variables and system and global configuration without changing the parent process.
Repository configuration remains available for explicit test cases.

Use property-based testing for Core contracts with FsCheck and Expecto.
Bound case counts and generated input sizes.
Preserve shrinking and failure replay diagnostics.
Keep specific interruption and recovery cases as example tests.

Tests for Unix behavior are skipped elsewhere; shell resolution remains platform-aware.
Full App tests bind loopback fake servers.
If sandbox restrictions cause `TcpListener` to report `SocketException (13)`, rerun those tests with the required permissions.
Optional tools under ignored `eval/` are outside the solution and CI.
