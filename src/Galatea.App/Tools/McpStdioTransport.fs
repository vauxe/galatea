namespace Galatea.App.Tools

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common

module internal McpStdioTransport =

    // Stdin and stdout carry newline-delimited JSON-RPC. Drain stderr so the child cannot block on a full pipe.
    let stdioTransport (maxMessageBytes: int) (command: string) (args: string list) : McpTransport =
        if maxMessageBytes <= 0 then
            invalidArg (nameof maxMessageBytes) "MCP stdio messages require a positive byte limit."

        let psi =
            ProcessStartInfo(
                command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        for a in args do
            psi.ArgumentList.Add a

        let owner =
            if OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() then
                Some(OwnedProcess.start psi)
            else
                None

        let proc =
            match owner with
            | Some owner -> owner.child
            | None ->
                let child = new Process(StartInfo = psi)

                try
                    if not (child.Start()) then
                        raise (IOException "MCP process did not start.")

                    child
                with _ ->
                    child.Dispose()
                    reraise ()

        // Drain bytes without buffering unterminated lines. Do not join diagnostics
        // outside the bounded process cleanup.
        task {
            try
                do! proc.StandardError.BaseStream.CopyToAsync Stream.Null
            // boundary: Diagnostics are discarded; a failed stderr drain needs no report.
            with _ ->
                ()
        }
        |> ignore

        let lines =
            BoundedLineReader(proc.StandardOutput.BaseStream, maxMessageBytes, drainOversizedLine = false)

        // A malformed or oversized message ends the connection: the server broke its framing contract.
        let receive () =
            task {
                match! lines.Read CancellationToken.None with
                | Some(Ok line) -> return Some line
                | Some(Error detail) -> return raise (InvalidDataException("mcp stdio message: " + detail))
                | None -> return None
            }

        let oversized () =
            InvalidDataException(sprintf "mcp stdio message exceeds the configured %d bytes" maxMessageBytes)

        // Calls may overlap, and a timed-out call can leave its deliberately unawaited send in flight. Serialize raw
        // UTF-8 writes so the process boundary has one explicit encoding and preserves line framing.
        let sendGate = new SemaphoreSlim(1, 1)
        let lifetime = McpLifetime("MCP stdio transport", sendGate.Dispose)

        { send =
            fun line ->
                task {
                    use _active = lifetime.Enter()

                    let bytes =
                        try
                            Utf8.encode line
                        with :? EncoderFallbackException as error ->
                            raise (InvalidDataException("mcp stdio message is not valid UTF-8", error))

                    if bytes.Length > maxMessageBytes then
                        raise (oversized ())

                    do! sendGate.WaitAsync()

                    try
                        ObjectDisposedException.ThrowIf(lifetime.IsClosed, "MCP stdio transport")
                        do! proc.StandardInput.BaseStream.WriteAsync(bytes.AsMemory())
                        do! proc.StandardInput.BaseStream.WriteAsync([| byte '\n' |].AsMemory())
                        do! proc.StandardInput.BaseStream.FlushAsync()
                    finally
                        sendGate.Release() |> ignore
                }
          receive = receive
          dispose =
            fun () ->
                lifetime.Close(fun () ->
                    match owner with
                    | Some owner -> owner.close ()
                    | None ->
                        try
                            if not proc.HasExited then
                                proc.Kill true

                            if not (proc.WaitForExit 5000) then
                                raise (TimeoutException "MCP stdio process did not stop after it was killed")
                        finally
                            proc.Dispose()) }
