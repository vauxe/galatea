namespace Galatea.App.Common

open System
open System.IO
open System.Threading
open System.Threading.Tasks

/// An owned, non-interactive command with separate captured output channels.
type ICommandProcess =
    inherit IDisposable

    abstract StandardOutput: Stream
    abstract StandardError: Stream
    abstract WaitForExitAsync: CancellationToken -> Task<int>
    abstract Stop: unit -> unit
