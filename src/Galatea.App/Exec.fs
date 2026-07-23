namespace Galatea.App

open System
open System.Diagnostics
open System.Runtime.InteropServices
open System.Text

// `run` executes UNCONFINED: the program has this process's full privileges. The owner opts into that authority explicitly.
module Exec =

    // Resolve which shell `run` executes a command line with. `run`'s contract is "interpret a shell command"
    // (pipes, &&, redirection, globs), so it needs a shell — but WHICH one is the owner's environment, not a
    // derived constant. An explicit config value wins; otherwise the platform default: the user's $SHELL (else bash,
    // found on PATH) with -lc on Unix; COMSPEC (else cmd.exe) with /c on Windows. Idempotent on an already-resolved
    // (non-empty) shell. The command strings the model writes are POSIX/bash-shaped, so a non-POSIX $SHELL (e.g. fish)
    // or Windows cmd has different semantics — the owner overrides `shell`/`shellArgs` on the tool access entry when
    // their host needs it.
    let resolveShell (shell: string) (shellArgs: string list) : string * string list =
        let isWindows = RuntimeInformation.IsOSPlatform OSPlatform.Windows

        let envOr name dflt =
            match Environment.GetEnvironmentVariable name with
            | null
            | "" -> dflt
            | v -> v

        let prog =
            if shell <> "" then shell
            elif isWindows then envOr "COMSPEC" "cmd.exe"
            else envOr "SHELL" "bash"

        let argv =
            if not (List.isEmpty shellArgs) then shellArgs
            elif isWindows then [ "/c" ]
            else [ "-lc" ]

        prog, argv

    let internal processStartInfo (program: string) (argv: string list) (cwd: string) =
        let utf8 = UTF8Encoding(false, true)

        let startInfo =
            ProcessStartInfo(
                program,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            )

        startInfo.StandardInputEncoding <- utf8

        if cwd <> "" then
            startInfo.WorkingDirectory <- cwd

        for argument in argv do
            startInfo.ArgumentList.Add argument

        startInfo
