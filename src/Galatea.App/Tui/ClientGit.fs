namespace Galatea.Tui

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

/// Reads only local Git metadata for the terminal chrome. A failed or unavailable
/// lookup has no user-facing error because Git is optional in a work directory.
module ClientGit =
    let private readBounded (stream: Stream) (cancellation: CancellationToken) =
        task {
            use output = new MemoryStream()
            let buffer = Array.zeroCreate<byte> 1024
            let mutable reading = true

            while reading do
                let! count = stream.ReadAsync(buffer.AsMemory(), cancellation)

                if count = 0 then
                    reading <- false
                elif output.Length + int64 count > 4096L then
                    raise (InvalidDataException "Git metadata output is too large.")
                else
                    output.Write(buffer, 0, count)

            return Encoding.UTF8.GetString(output.ToArray())
        }

    let readBranch (workdir: string) (cancellation: CancellationToken) : Task<string option> =
        task {
            let usableDirectory =
                not (String.IsNullOrWhiteSpace workdir)
                && Path.IsPathFullyQualified workdir
                && Directory.Exists workdir

            if not usableDirectory then
                return None
            else
                try
                    let start = ProcessStartInfo("git", UseShellExecute = false)
                    start.WorkingDirectory <- workdir
                    start.RedirectStandardOutput <- true
                    start.RedirectStandardError <- true
                    start.CreateNoWindow <- true
                    start.Environment["GIT_OPTIONAL_LOCKS"] <- "0"
                    start.Environment["GIT_TERMINAL_PROMPT"] <- "0"

                    for name in
                        [ "GIT_DIR"
                          "GIT_WORK_TREE"
                          "GIT_COMMON_DIR"
                          "GIT_INDEX_FILE"
                          "GIT_NAMESPACE"
                          "GIT_CEILING_DIRECTORIES" ] do
                        start.Environment.Remove name |> ignore

                    start.ArgumentList.Add "--no-optional-locks"
                    start.ArgumentList.Add "symbolic-ref"
                    start.ArgumentList.Add "--quiet"
                    start.ArgumentList.Add "--short"
                    start.ArgumentList.Add "HEAD"

                    use child = new Process(StartInfo = start)

                    if not (child.Start()) then
                        return None
                    else
                        use limit = CancellationTokenSource.CreateLinkedTokenSource cancellation
                        limit.CancelAfter(TimeSpan.FromSeconds 2.)

                        try
                            let output = readBounded child.StandardOutput.BaseStream limit.Token
                            let error = readBounded child.StandardError.BaseStream limit.Token
                            let exited = child.WaitForExitAsync limit.Token
                            do! Task.WhenAll(output :> Task, error :> Task, exited)
                            let branch = output.Result.TrimEnd('\r', '\n')

                            if
                                child.ExitCode = 0
                                && branch.Length > 0
                                && not (branch |> Seq.exists Char.IsControl)
                            then
                                return Some branch
                            elif child.ExitCode = 1 && branch.Length = 0 then
                                return Some "detached"
                            else
                                return None
                        // The branch label is best effort; stop the helper and show no branch.
                        with _ ->
                            try
                                if not child.HasExited then
                                    child.Kill(true)

                                do! child.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds 500.)
                            // Best-effort termination of a helper that already failed.
                            with _ ->
                                ()

                            return None
                // The branch label is best effort; any failure shows no branch.
                with _ ->
                    return None
        }
