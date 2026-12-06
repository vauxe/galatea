module Aot

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text.RegularExpressions
open System.Threading

let private rid = RuntimeInformation.RuntimeIdentifier

let private executableName =
    if OperatingSystem.IsWindows() then
        "galatea.exe"
    else
        "galatea"

let private output repo =
    Path.Combine(repo, "artifacts", "publish-aot", rid)

let private rejectLink (path: string) =
    if
        File.GetAttributes(path) &&& FileAttributes.ReparsePoint
        <> enum<FileAttributes> 0
    then
        invalidOp $"Expected a delivery path without links: {path}."

let private validate directory =
    rejectLink directory

    let entries = Directory.GetFileSystemEntries directory |> Array.map Path.GetFileName

    if
        entries <> [| executableName |]
        || not (File.Exists(Path.Combine(directory, executableName)))
    then
        let found = String.concat ", " entries
        invalidOp $"Expected only {executableName} in {directory}. Found {found}."

    let path = Path.Combine(directory, executableName)

    rejectLink path

    if not (OperatingSystem.IsWindows()) then
        let execute =
            UnixFileMode.UserExecute
            ||| UnixFileMode.GroupExecute
            ||| UnixFileMode.OtherExecute

        if
            Galatea.UnixFileStatus.entry path |> Option.map (fun (kind, _, _) -> kind)
            <> Some 0x8000
            || File.GetUnixFileMode(path) &&& execute = enum 0
        then
            invalidOp $"Expected a regular file with execute permission: {path}."

let private underRoot roots (path: string) =
    roots
    |> List.exists (fun root -> path.StartsWith(root + "/", StringComparison.Ordinal))

let private systemLibrary roots (path: string) =
    underRoot roots path && not (path.Split('/') |> Array.contains "..")

let private linuxRoots = [ "/lib"; "/lib64"; "/usr/lib"; "/usr/lib64" ]

let internal linuxLibraryPath path = systemLibrary linuxRoots path

let internal validateMachOLibraries binary output =
    use reader = new StringReader(output)
    AotProcess.require (reader.ReadLine() = binary + ":") "Unexpected otool -L header."
    let mutable entry = reader.ReadLine()
    AotProcess.require (not (isNull entry)) "Missing otool -L dependencies."

    while not (isNull entry) do
        let line = nonNull entry
        let m = Regex.Match(line, @"\A\s+(/.+) \(compatibility version [^()]+\)\z")

        AotProcess.require
            (m.Success
             && systemLibrary [ "/usr/lib"; "/System/Library/Frameworks" ] m.Groups[1].Value)
            $"Unexpected otool -L entry: {line}"

        entry <- reader.ReadLine()

let private inspect token repo directory =
    task {
        validate directory
        let binary = Path.Combine(directory, executableName)
        let environment = Map.ofList [ "PATH", "/bin:/usr/bin"; "LC_ALL", "C" ]

        let run tool args =
            AotProcess.capture token repo environment (Path.Combine("/usr/bin", tool)) args

        let size = FileInfo(binary).Length
        let mib = float size / 1048576.

        if OperatingSystem.IsLinux() then

            let allowed =
                set
                    [
                        "libc.so.6"
                        "libm.so.6"
                        "libgcc_s.so.1"
                        "libstdc++.so.6"
                        "libdl.so.2"
                        "libpthread.so.0"
                        "librt.so.1"
                        "ld-linux-x86-64.so.2"
                        "ld-linux-aarch64.so.1"
                    ]

            let canonical option path =
                task {
                    let! path = run "realpath" [ option; "--"; path ]
                    return path.TrimEnd('\n')
                }

            let! roots =
                linuxRoots |> List.map (canonical "-m") |> System.Threading.Tasks.Task.WhenAll

            let roots = roots |> Array.distinct |> List.ofArray

            let! deps = run "ldd" [ binary ]
            Console.Write deps
            use reader = new StringReader(deps)
            let mutable entry = reader.ReadLine()

            while not (isNull entry) do
                let line = (nonNull entry).Trim()

                if not (Regex.IsMatch(line, @"\Alinux-vdso\.so\.1 \(0x[0-9a-f]+\)\z")) then
                    let m = Regex.Match(line, @"\A(?:(\S+) => )?(/\S+) \(0x[0-9a-f]+\)\z")
                    AotProcess.require m.Success $"Unresolved or unexpected ldd entry: {line}"
                    let path = m.Groups[2].Value
                    AotProcess.require (linuxLibraryPath path) $"Unexpected ldd library path: {line}"
                    let file = Path.GetFileName path
                    let name = if m.Groups[1].Success then m.Groups[1].Value else file
                    let! resolved = canonical "-e" path

                    AotProcess.require
                        (allowed.Contains name && allowed.Contains file && underRoot roots resolved)
                        $"Unexpected shared library: {line}"

                entry <- reader.ReadLine()

            let! versions = run "readelf" [ "--version-info"; "--wide"; binary ]

            let maximum =
                Regex.Matches(versions, @"Name: GLIBC_(\d+(?:\.\d+)+)")
                |> Seq.map (fun m -> m.Groups[1].Value.Split('.') |> Array.map int |> Array.toList)
                |> Seq.max
                |> List.map string
                |> String.concat "."

            printfn "%d bytes (%.3f MiB); highest GLIBC_%s" size mib maximum
        elif OperatingSystem.IsMacOS() then
            let! deps = run "otool" [ "-L"; binary ]
            Console.Write deps
            validateMachOLibraries binary deps
            printfn "%d bytes (%.3f MiB)" size mib
    }

let internal publishWith (destination: string) publish inspect =
    let parent = Path.GetDirectoryName destination |> nonNull
    Directory.CreateDirectory parent |> ignore

    let staging =
        Directory.CreateDirectory(Path.Combine(parent, $".publish-{Guid.NewGuid():N}"))

    try
        let delivery =
            Directory.CreateDirectory(Path.Combine(staging.FullName, "bin")).FullName

        let symbols = Path.Combine(staging.FullName, "symbols")
        publish delivery

        for path in Directory.GetFileSystemEntries delivery do
            let name = Path.GetFileName path

            if name = "Galatea.App.dbg" || name = "Galatea.App.dSYM" then
                Directory.CreateDirectory symbols |> ignore
                let target = Path.Combine(symbols, name)

                if Directory.Exists path then
                    Directory.Move(path, target)
                else
                    File.Move(path, target)

        inspect delivery
        Directory.CreateDirectory destination |> ignore
        rejectLink destination

        let binary = Path.Combine(destination, executableName)

        if Directory.GetFileSystemEntries(destination) |> Array.exists ((<>) binary) then
            invalidOp $"Unexpected existing files in {destination}."

        let candidate = Path.Combine(delivery, executableName)

        // A binary can become current only after its immutable symbol bundle is available.
        if Directory.Exists symbols then
            let root = Directory.CreateDirectory(destination + "-symbols").FullName
            rejectLink root

            let digest =
                use file = File.OpenRead candidate
                SHA256.HashData file |> Convert.ToHexStringLower

            let version = Path.Combine(root, digest)

            try
                Directory.Move(symbols, version)
            with :? IOException when Directory.Exists version ->
                rejectLink version

            printfn "Debug symbols: %s" version

        File.Move(candidate, binary, true)
        validate destination
    finally
        staging.Delete true

let publish repo =
    publishWith
        (output repo)
        (fun delivery ->
            TestProcess.runCommand
                repo
                "dotnet"
                [
                    "publish"
                    "src/Galatea.App/Galatea.App.fsproj"
                    "-c"
                    "Release"
                    "-r"
                    rid
                    "-p:PublishAot=true"
                    "-p:RestoreLockedMode=true"
                    "-o"
                    delivery
                ])
        (fun delivery -> (inspect CancellationToken.None repo delivery).GetAwaiter().GetResult())

let smoke repo =
    if not (OperatingSystem.IsLinux()) then
        invalidOp "The packaged PTY, process lifetime and llvmpipe checks require Linux."

    let directory = output repo

    AotProcess.withDescendants (fun token root ->
        task {
            do! inspect token repo directory
            do! AotSmoke.run token repo (Path.Combine(directory, executableName)) root
        })
