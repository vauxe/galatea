namespace Galatea.App.Common

open System
open System.Threading.Tasks

/// One wait budget for independent host resources. A timeout does not prove termination.
/// Each nested owner waits one step less than the owner waiting for it, so the innermost
/// owner reports its specific failure before an outer wait expires with a generic one.
module internal ResourceCleanup =
    let timeout = TimeSpan.FromSeconds 5.
    /// The parent waits 3.5 seconds for the process owner.
    let processTimeout = TimeSpan.FromSeconds 3.5
    /// Descendant cleanup inside the process-owner helper.
    let descendantTimeout = processTimeout - TimeSpan.FromMilliseconds 500.

    let close (timeout: TimeSpan) (resources: (string * (unit -> unit)) list) =
        task {
            if timeout <= TimeSpan.Zero then
                invalidArg "timeout" "Cleanup timeout must be positive."

            let pending =
                resources
                |> List.map (fun (name, release) ->
                    name,
                    Task.Run(fun () ->
                        try
                            release ()
                            None
                        // boundary: Ordered cleanup isolates per-resource failure so remaining resources still close.
                        with failure ->
                            Some(name + ": " + failure.Message)))

            let joined = pending |> List.map snd |> Task.WhenAll

            try
                let! _ = joined.WaitAsync timeout
                ()
            with :? TimeoutException ->
                ()

            return
                pending
                |> List.choose (fun (name, work) ->
                    if work.IsCompletedSuccessfully then
                        work.Result
                    else
                        Some(
                            name
                            + ": cleanup did not finish within the wait limit; resource state is unknown."
                        ))
        }
