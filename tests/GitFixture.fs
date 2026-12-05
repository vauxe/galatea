module Galatea.GitFixture

open System
open System.Diagnostics
open System.IO

let quotedGitPath (searchPath: string) =
    let execute =
        UnixFileMode.UserExecute
        ||| UnixFileMode.GroupExecute
        ||| UnixFileMode.OtherExecute

    let path =
        searchPath.Split(Path.PathSeparator)
        |> Array.map (fun directory -> Path.GetFullPath(Path.Combine(directory, "git")))
        |> Array.find (fun candidate ->
            File.Exists candidate
            && (OperatingSystem.IsWindows()
                || File.GetUnixFileMode candidate &&& execute <> enum<UnixFileMode> 0))

    "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'"

let run directory arguments =
    let config = Path.GetTempFileName()

    try
        let start =
            ProcessStartInfo("git", WorkingDirectory = directory, UseShellExecute = false)

        start.RedirectStandardOutput <- true
        start.RedirectStandardError <- true

        // Keep repository configuration, but never use the developer's repository or Git configuration.
        for key in start.Environment.Keys |> Seq.toArray do
            if key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) then
                start.Environment.Remove key |> ignore

        start.Environment["GIT_CONFIG_NOSYSTEM"] <- "1"
        start.Environment["GIT_CONFIG_GLOBAL"] <- config
        arguments |> List.iter start.ArgumentList.Add
        use child = new Process(StartInfo = start)

        if not (child.Start()) then
            failwith "Could not start Git fixture."

        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()

        if not (child.WaitForExit 5000) then
            child.Kill(true)
            child.WaitForExit()
            failwith "Git fixture timed out."

        if child.ExitCode <> 0 then
            failwithf "Git fixture failed (exit %d): %s%s" child.ExitCode output.Result errors.Result
    finally
        File.Delete config
