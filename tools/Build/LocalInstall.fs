module internal Galatea.Build.LocalInstall

open System
open System.Buffers.Binary
open System.IO
open System.Security.Cryptography
open System.Text

let private absolutePath name (path: string) =
    if String.IsNullOrWhiteSpace path || not (Path.IsPathRooted path) then
        invalidArg name "Local installation requires a nonblank absolute path."

    Path.GetFullPath path

let resolvePaths (profile: string) =
    let profile = absolutePath "profile" profile
    Path.Combine(profile, ".local", "share", "galatea"), Path.Combine(profile, ".local", "bin")

let private fingerprint directory =
    use hash = IncrementalHash.CreateHash HashAlgorithmName.SHA256

    let length = Array.zeroCreate<byte> sizeof<int>

    let feed (value: string) =
        let bytes = Encoding.UTF8.GetBytes value
        BinaryPrimitives.WriteInt32LittleEndian(length.AsSpan(), bytes.Length)
        hash.AppendData length
        hash.AppendData bytes

    let rec visit path =
        for entry in Directory.EnumerateFileSystemEntries path |> Seq.sort do
            match Galatea.UnixFileStatus.pathStatus entry with
            | Some status ->
                feed (Path.GetRelativePath(directory, entry))
                feed (string status.mode)

                match status.mode &&& 0xf000us with
                | 0x4000us -> visit entry
                | 0x8000us ->
                    use input = File.OpenRead entry
                    hash.AppendData(SHA256.HashData input)
                | _ -> invalidOp "The publish directory must contain regular files and directories."
            | None -> raise (FileNotFoundException("A publish entry disappeared.", entry))

    visit directory
    Convert.ToHexStringLower(hash.GetHashAndReset())

let install root bin publish =
    if not (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) then
        invalidOp "Local installation supports Linux and macOS only."

    let root = absolutePath "root" root
    let bin = absolutePath "bin" bin
    Directory.CreateDirectory root |> ignore
    Directory.CreateDirectory bin |> ignore

    use lease =
        Galatea.UnixFileStatus.openLock
            (Path.Combine(root, "install.lock"))
            Galatea.UnixFileStatus.StoreLockMode.Exclusive
            false

    let suffix = Guid.NewGuid().ToString("N")
    let staging = Path.Combine(root, ".stage-" + suffix)
    let command = Path.Combine(bin, "galatea")
    let temporaryLink = Path.Combine(bin, ".galatea-" + suffix)
    Directory.CreateDirectory staging |> ignore

    try
        publish staging

        if not (File.Exists(Path.Combine(staging, "Galatea.App"))) then
            invalidOp "Publish did not produce the Galatea.App executable."

        let rec syncTree directory =
            for path in Directory.EnumerateFiles directory do
                use file = File.OpenHandle(path)
                RandomAccess.FlushToDisk file

            for child in Directory.EnumerateDirectories directory do
                syncTree child

            Galatea.UnixFileStatus.syncDirectory directory

        let digest = fingerprint staging
        let version = Path.Combine(root, "version-" + digest)

        let added = not (Directory.Exists version)

        if added then
            syncTree staging
            Directory.Move(staging, version)
        elif
            not (isNull (DirectoryInfo(version).LinkTarget))
            || fingerprint version <> digest
        then
            invalidOp "An installed version no longer matches its content digest."

        try
            Galatea.UnixFileStatus.syncDirectory root

            File.CreateSymbolicLink(temporaryLink, Path.Combine(version, "Galatea.App"))
            |> ignore

            File.Move(temporaryLink, command, true)
        // boundary: An unsuccessful link replacement leaves only a new, unreferenced version to remove.
        with _ ->
            if added then
                Directory.Delete(version, true)

            reraise ()

        Galatea.UnixFileStatus.syncDirectory bin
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
