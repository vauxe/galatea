namespace Galatea.App

open System
open System.Threading.Tasks

/// One wait budget for independent host resources. A timeout does not prove termination.
module internal ResourceCleanup =
    let timeout = TimeSpan.FromSeconds 5.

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

    let combine outcome failures =
        match outcome, failures with
        | _, [] -> outcome
        | Ok(), failures -> Error(String.concat "\n" failures)
        | Error primary, failures -> Error(String.concat "\n" (primary :: failures))
