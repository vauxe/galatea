module Aot

open System
open System.IO
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open System.Threading

let private rid = RuntimeInformation.RuntimeIdentifier

let private output repo =
    Path.Combine(repo, "artifacts", "publish-aot", rid)

let private rejectLink path =
    if not (isNull (FileInfo(path).LinkTarget)) then
        invalidOp $"Expected a delivery path without links: {path}."

let private validate directory =
    rejectLink directory
    let file = ProcessRunner.executable directory (enum<UnixFileMode> 0o111)
    let entries = Directory.GetFileSystemEntries directory

    if entries <> [| file.FullName |] then
        let found = String.concat ", " entries
        invalidOp $"Expected only galatea in {directory}. Found {found}."

    file

let private macOSLibrary (path: string) =
    not (path.Split('/') |> Array.contains "..")
    && (path.StartsWith("/usr/lib/", StringComparison.Ordinal)
        || path.StartsWith("/System/Library/Frameworks/", StringComparison.Ordinal))

let private inspect token repo directory =
    task {
        let file = validate directory
        let binary = file.FullName
        let environment = [ "PATH", "/bin:/usr/bin"; "LC_ALL", "C" ]

        let run tool args =
            ProcessRunner.capture token repo environment (Path.Combine("/usr/bin", tool)) args

        let size = file.Length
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

            let! info = run "readelf" [ "--dynamic"; "--version-info"; "--wide"; binary ]
            let needed = info.Split('\n') |> Array.filter (fun line -> line.Contains "(NEEDED)")

            if needed.Length = 0 then
                invalidOp "Missing NEEDED entries in readelf output."

            for line in needed do
                printfn "%s" line
                let m = Regex.Match(line, @"\A[^(]*\(NEEDED\)\s+Shared library: \[([^\]]+)\]\z")

                if not (m.Success && allowed.Contains m.Groups[1].Value) then
                    invalidOp $"Unexpected shared library: {line}"

            if info.Contains "(RPATH)" || info.Contains "(RUNPATH)" then
                invalidOp "NativeAOT delivery must not set RPATH or RUNPATH."

            let maximum =
                Regex.Matches(info, @"Name: GLIBC_(\d+(?:\.\d+)+)")
                |> Seq.map (fun m -> Version.Parse m.Groups[1].Value)
                |> Seq.max

            printfn "%d bytes (%.3f MiB); highest GLIBC_%O" size mib maximum
        elif OperatingSystem.IsMacOS() then
            let! deps = run "otool" [ "-L"; binary ]
            Console.Write deps
            let lines = deps.TrimEnd('\n').Split('\n')

            if lines.Length < 2 || lines[0] <> binary + ":" then
                invalidOp "Unexpected otool -L header or missing dependencies."

            for line in lines[1..] do
                let m = Regex.Match(line, @"\A\s+(/.+) \(compatibility version [^()]+\)\z")

                if not (m.Success && macOSLibrary m.Groups[1].Value) then
                    invalidOp $"Unexpected otool -L entry: {line}"

            printfn "%d bytes (%.3f MiB)" size mib
        else
            invalidOp $"Unsupported AOT host: {rid}."

        return binary
    }

let private hasLld () =
    match Environment.GetEnvironmentVariable "PATH" with
    | null -> false
    | path ->
        path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        |> Array.exists (fun directory ->
            let linker = Path.Combine(directory, "ld.lld")

            File.Exists linker
            && File.GetUnixFileMode linker &&& enum<UnixFileMode> 0o111 <> enum 0)

let publish repo =
    let destination = output repo

    let staging =
        Directory.CreateDirectory(Path.Combine(destination, "..", $".publish-{Guid.NewGuid():N}"))

    try
        let delivery = Path.Combine(staging.FullName, "bin")

        ProcessRunner.publish
            repo
            delivery
            [
                "-r"
                rid
                "-p:PublishAot=true"
                "-p:RestoreLockedMode=true"
                if OperatingSystem.IsLinux() && hasLld () then
                    "-p:LinkerFlavor=lld"
            ]

        let symbols = Path.Combine(staging.FullName, "symbols")

        for name in [ "galatea.dbg"; "galatea.dSYM" ] do
            let path = Path.Combine(delivery, name)
            rejectLink path
            let isDirectory = Directory.Exists path

            if isDirectory || File.Exists path then
                Directory.CreateDirectory symbols |> ignore
                let target = Path.Combine(symbols, name)

                if isDirectory then
                    Directory.Move(path, target)
                else
                    File.Move(path, target)

        let candidate =
            (inspect CancellationToken.None repo delivery).GetAwaiter().GetResult()

        Directory.CreateDirectory destination |> ignore
        rejectLink destination
        let binary = Path.Combine(destination, "galatea")

        if Directory.GetFileSystemEntries(destination) |> Array.exists ((<>) binary) then
            invalidOp $"Unexpected existing files in {destination}."

        let symbolDir = destination + "-symbols"
        rejectLink symbolDir

        if Directory.Exists symbolDir then
            Directory.Delete(symbolDir, true)

        if Directory.Exists symbols then
            Directory.Move(symbols, symbolDir)
            printfn "Debug symbols: %s" symbolDir

        File.Move(candidate, binary, true)
        validate destination |> ignore
    finally
        staging.Delete true

let smoke repo =
    task {
        use cancel = new CancellationTokenSource()

        let handle (context: PosixSignalContext) =
            context.Cancel <- true
            cancel.Cancel()

        use _interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, handle)
        use _terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, handle)
        use _hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, handle)
        let root = Directory.CreateTempSubdirectory("ga-aot-")

        try
            let! binary = inspect cancel.Token repo (output repo)
            do! AotSmoke.run cancel.Token binary root.FullName
        finally
            root.Delete true
    }
