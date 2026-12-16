module internal Galatea.Build.LocalInstall

open System
open System.IO

let install (profile: string) publish =
    let supported = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()

    if not supported || not (Path.IsPathFullyQualified profile) then
        invalidOp "Local installation requires Linux or macOS and an absolute home directory."

    let root = Directory.CreateDirectory(Path.Combine(profile, ".local/share/galatea"))
    // Keep the inode stable across installs, including previous-version cleanup.
    use _lease =
        File.Open(
            Path.Combine(root.FullName, "install.lock"),
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None
        )

    let bin = Directory.CreateDirectory(Path.Combine(profile, ".local/bin")).FullName
    let command = Path.Combine(bin, "galatea")
    let id = Guid.NewGuid().ToString("N")
    let version = Path.Combine(root.FullName, "version-" + id)
    let link = FileInfo(Path.Combine(bin, ".galatea-" + id))
    let staging = root.CreateSubdirectory(".stage-" + id)

    let candidates, previous =
        try
            publish staging.FullName

            let file = ProcessRunner.executable staging.FullName UnixFileMode.UserExecute
            let candidates = root.GetDirectories("version-*")

            let previous =
                match FileInfo(command).LinkTarget with
                | null -> null
                | target -> Path.GetDirectoryName(Path.GetFullPath(target, bin))

            link.CreateAsSymbolicLink(Path.Combine(version, file.Name))
            staging.MoveTo version
            File.Move(link.FullName, command, true)
            candidates, previous
        with _ ->
            // boundary: MoveTo keeps staging pointed at the unpublished directory until the swap succeeds.
            link.Delete()
            staging.Delete true
            reraise ()

    for directory in candidates do
        try
            if previous <> directory.FullName && isNull directory.LinkTarget then
                directory.Delete true
        with
        | :? DirectoryNotFoundException
        | :? FileNotFoundException -> ()

    printfn "Installed: %s" command
    let path = defaultArg (Option.ofObj (Environment.GetEnvironmentVariable "PATH")) ""
    let inBin (entry: string) = entry.TrimEnd('/') = bin

    if not (Array.exists inBin (path.Split Path.PathSeparator)) then
        printfn "Add %s to PATH to run galatea by name." bin

let run repo =
    let profile = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
    install profile (fun staging -> ProcessRunner.publish repo staging [ "--no-restore"; "--self-contained"; "false" ])
