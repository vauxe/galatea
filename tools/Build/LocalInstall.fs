module internal Galatea.Build.LocalInstall

open System
open System.IO

let private absolutePath name (path: string) =
    if String.IsNullOrWhiteSpace path || not (Path.IsPathRooted path) then
        invalidArg name "Local installation requires a nonblank absolute path."

    Path.GetFullPath path

let resolvePaths (profile: string) =
    let profile = absolutePath "profile" profile
    Path.Combine(profile, ".local", "share", "galatea"), Path.Combine(profile, ".local", "bin")

let install root bin publish =
    if not (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) then
        invalidOp "Local installation supports Linux and macOS only."

    let root = absolutePath "root" root
    let bin = absolutePath "bin" bin
    Directory.CreateDirectory root |> ignore
    Directory.CreateDirectory bin |> ignore
    // Serialize installers so rollback always restores the installation this operation replaced.
    use lease =
        new FileStream(Path.Combine(root, "install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)

    let suffix = Guid.NewGuid().ToString("N")
    let staging = Path.Combine(root, "staging-" + suffix)
    let backup = Path.Combine(root, "backup-" + suffix)
    let app = Path.Combine(root, "app")
    let command = Path.Combine(bin, "galatea")
    let temporaryLink = Path.Combine(bin, ".galatea-" + suffix)
    Directory.CreateDirectory staging |> ignore

    try
        publish staging

        // Publishing must supply the apphost before we replace a working command.
        if not (File.Exists(Path.Combine(staging, "Galatea.App"))) then
            invalidOp "Publish did not produce the Galatea.App executable."

        File.CreateSymbolicLink(temporaryLink, Path.Combine(app, "Galatea.App"))
        |> ignore

        let hadInstall = Directory.Exists app

        if hadInstall then
            Directory.Move(app, backup)

        try
            Directory.Move(staging, app)

            try
                File.Move(temporaryLink, command, true)
            with _ ->
                Directory.Move(app, staging)
                reraise ()
        with _ ->
            if hadInstall then
                Directory.Move(backup, app)

            reraise ()

        if hadInstall then
            Directory.Delete(backup, true)

        command
    finally
        File.Delete temporaryLink

        if Directory.Exists staging then
            Directory.Delete(staging, true)

let run repo =
    let root, bin =
        Environment.GetFolderPath Environment.SpecialFolder.UserProfile |> resolvePaths

    let command =
        install root bin (fun staging ->
            TestProcess.runCommand
                repo
                "dotnet"
                [
                    "publish"
                    "src/Galatea.App/Galatea.App.fsproj"
                    "--configuration"
                    "Release"
                    "--no-restore"
                    "--self-contained"
                    "false"
                    "--output"
                    staging
                ])

    printfn "Installed: %s" command
    printfn "If a background host is running, run 'galatea stop' to use the new installation on the next launch."

    let path =
        Environment.GetEnvironmentVariable "PATH"
        |> Option.ofObj
        |> Option.defaultValue ""

    if
        not (
            path.Split(Path.PathSeparator)
            |> Array.exists (fun entry ->
                String.Equals(entry.TrimEnd(Path.DirectorySeparatorChar), bin, StringComparison.Ordinal))
        )
    then
        printfn "Add %s to PATH to run galatea by name." bin
