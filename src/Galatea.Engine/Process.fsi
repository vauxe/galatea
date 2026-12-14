namespace Galatea.Engine

open System
open System.Threading
open System.Threading.Tasks

type ExecRequest =
    {
        cmd: string
        cwd: string
        waitMs: int
        pty: bool
        background: bool
        notifyAfterMs: int option
        stallTimeoutMs: int option
        env: Map<string, string>
        logDir: string
    }

[<RequireQualifiedAccess>]
type ProcessStatus =
    | Running
    | Stalled
    | Exited of exitCode: int

type ProcessReply =
    {
        procId: string
        status: ProcessStatus
        output: string
        truncated: bool
        logPath: string
    }

type ProcessSummary =
    {
        procId: string
        launchCommand: string
        notifyAt: DateTimeOffset option
    }

type ProcessContext =
    {
        launchCommand: string
        cwd: string
        recentStdin: string
        recentOutput: string
    }

type DirectRequest =
    {
        command: string
        args: string list
        cwd: string
        env: Map<string, string>
        stdin: byte[]
        timeoutMs: int
        maxOutputBytes: int
    }

type DirectResult =
    {
        exitCode: int
        stdout: byte[]
        stderr: byte[]
        truncated: bool
    }

module internal Spawn =
    module PollReactor =
        val tryPack:
            add: (int -> int16 -> unit) ->
            ready: Task ->
            first: int ->
            second: int ->
            leader: int ->
            events: int16 ->
                bool

module Process =
    /// The daemon owner supplies the filtered environment and reaps the returned PID.
    val spawnDetached: exe: string -> args: string list -> env: string list -> cwd: string -> int
    val waitDetached: pid: int -> block: bool -> bool
    val killDetached: pid: int -> signal: int -> unit

    val internal outputEncoding: System.Text.Encoding
    val internal utf8PrefixLength: bytes: byte[] -> count: int -> int

    /// Pipe streams for a long-lived server. The owner drains stderr and reaps the process group.
    val internal spawnSeparate:
        command: string ->
        args: string list ->
        maxBufferedBytes: int ->
        ct: CancellationToken ->
            Task<Result<IO.Stream * IO.Stream * (unit -> Task), string>>

    /// Host helpers use absolute executables or the absolute entries of the supplied host PATH.
    val runDirect: request: DirectRequest -> ct: CancellationToken -> Task<Result<DirectResult, string>>

[<Sealed; NoEquality; NoComparison>]
type ProcessTable =
    /// Limits active processes only when supplied. Retains the latest 256 exits for late waits.
    new: ?maxConcurrent: int * ?maxLogBytes: int * ?onChanged: (ProcessSummary list -> unit) -> ProcessTable
    member Exec: req: ExecRequest * ct: CancellationToken -> Task<Result<ProcessReply, string>>

    member Send:
        procId: string * input: string * sendEof: bool * waitMs: int * ct: CancellationToken ->
            Task<Result<ProcessReply, string>>

    member Wait:
        procId: string * waitMs: int * stallTimeoutMs: int option * ct: CancellationToken ->
            Task<Result<ProcessReply, string>>

    member Kill: procId: string * graceMs: int -> Task<Result<unit, string>>
    member ListActive: unit -> ProcessSummary list
    member TryGetContext: procId: string -> ProcessContext option
    member DisposeAsync: unit -> ValueTask
    interface IAsyncDisposable
    interface IDisposable
