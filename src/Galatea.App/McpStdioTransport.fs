namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal McpStdioTransport =

    // stdio transport over a spawned process: its stdin/stdout carry newline-delimited JSON-RPC. stderr is the
    // server's own diagnostics; we don't read it (drain it so the pipe can't fill and block the child).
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

        let proc = new Process(StartInfo = psi)
        proc.Start() |> ignore

        // Drain diagnostics as bytes. Line-oriented APIs accumulate an unterminated line without a bound. Disposal does
        // not join this task: an unconfined descendant may inherit stderr after the root process has already stopped.
        task {
            try
                do! proc.StandardError.BaseStream.CopyToAsync Stream.Null
            with _ ->
                ()
        }
        |> ignore

        let strictUtf8 = UTF8Encoding(false, true)

        let receive =
            BoundedIO.utf8LineReader maxMessageBytes "mcp stdio message" proc.StandardOutput.BaseStream

        let oversized () =
            InvalidDataException(sprintf "mcp stdio message exceeds the configured %d bytes" maxMessageBytes)

        // Calls may overlap, and a timed-out call can leave its deliberately unawaited send in flight. Serialize raw
        // UTF-8 writes so the process boundary has one explicit encoding and preserves line framing.
        let sendGate = new SemaphoreSlim(1, 1)

        { send =
            fun line ->
                task {
                    let bytes =
                        try
                            strictUtf8.GetBytes line
                        with :? EncoderFallbackException as error ->
                            raise (InvalidDataException("mcp stdio message is not valid UTF-8", error))

                    if bytes.Length > maxMessageBytes then
                        raise (oversized ())

                    do! sendGate.WaitAsync()

                    try
                        do! proc.StandardInput.BaseStream.WriteAsync(bytes.AsMemory())
                        do! proc.StandardInput.BaseStream.WriteAsync([| byte '\n' |].AsMemory())
                        do! proc.StandardInput.BaseStream.FlushAsync()
                    finally
                        sendGate.Release() |> ignore
                }
          receive = receive
          dispose =
            fun () ->
                try
                    if not proc.HasExited then
                        proc.Kill true

                    if not (proc.WaitForExit 5000) then
                        raise (TimeoutException "MCP stdio process did not stop after it was killed")

                finally
                    proc.Dispose()
                    sendGate.Dispose() }
