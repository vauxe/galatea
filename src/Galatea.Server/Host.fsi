namespace Galatea.Server

open System
open System.Net
open System.Threading
open System.Threading.Tasks
open Galatea.Engine

module Protocol =
    val version: int
    val canUpgrade: binaryHash: string -> HealthInfo -> bool
    val requireCompatible: HealthInfo -> unit

module internal ServerSocket =
    val socketPath: home: string -> string
    val verify: path: string -> Galatea.UnixFileStatus.FileStatus

[<Sealed; NoEquality; NoComparison>]
type Host =
    /// A successful start transfers ownership of the engine to the host.
    static member StartAsync:
        home: string *
        engine: SessionEngine *
        ?listenTcp: IPEndPoint *
        ?binaryHash: string *
        ?tokenFile: string *
        ?token: string *
        ?ct: CancellationToken ->
            Task<Host>

    member TcpEndpoint: IPEndPoint option
    member Completion: Task
    member DisposeAsync: unit -> ValueTask
    interface IAsyncDisposable
