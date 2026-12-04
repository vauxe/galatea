module Aot

open System
open System.IO
open System.Runtime.InteropServices

let private rid = RuntimeInformation.RuntimeIdentifier

let private executableName =
    if OperatingSystem.IsWindows() then
        "galatea.exe"
    else
        "galatea"

let private output repo =
    Path.Combine(repo, "artifacts", "publish-aot", rid)

let private rejectLink (path: string) =
    if File.GetAttributes(path).HasFlag FileAttributes.ReparsePoint then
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

let private inspect repo directory =
    validate directory

    if OperatingSystem.IsLinux() then
        TestProcess.runCommand
            repo
            "python3"
            [ "-E"; "-B"; "tools/Build/elf.py"; Path.Combine(directory, executableName) ]

let publish repo =
    let destination = output repo
    let parent = Path.GetDirectoryName destination |> nonNull
    Directory.CreateDirectory parent |> ignore

    let staging =
        Directory.CreateDirectory(Path.Combine(parent, $".publish-{Guid.NewGuid():N}"))

    try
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
                staging.FullName
            ]

        for path in Directory.GetFileSystemEntries staging.FullName do
            let name = Path.GetFileName path

            if name = "Galatea.App.dbg" || name = "Galatea.App.dSYM" then
                let symbols = Directory.CreateDirectory(destination + "-symbols")

                if Directory.Exists path then
                    TestProcess.runCommand repo "cp" [ "-R"; path; symbols.FullName ]
                    Directory.Delete(path, true)
                else
                    File.Move(path, Path.Combine(symbols.FullName, name), true)

        inspect repo staging.FullName
        Directory.CreateDirectory destination |> ignore
        rejectLink destination

        let binary = Path.Combine(destination, executableName)

        if Directory.GetFileSystemEntries(destination) |> Array.exists ((<>) binary) then
            invalidOp $"Unexpected existing files in {destination}."

        File.Move(Path.Combine(staging.FullName, executableName), binary, true)
        validate destination
    finally
        staging.Delete true

let smoke repo =
    if not (OperatingSystem.IsLinux()) then
        invalidOp "The packaged PTY, process lifetime and llvmpipe checks require Linux."

    let directory = output repo
    inspect repo directory
    TestProcess.runCommand repo "python3" [ "-E"; "-B"; "tests/Aot/smoke.py"; Path.Combine(directory, executableName) ]
