module Galatea.Build.AotTests

open System
open System.IO
open System.Security.Cryptography
open System.Text
open Expecto

let tests =
    testList
        "unit.AOT dependency inspection"
        [
            testCase "ldd paths must already name a system library before canonicalization" (fun () ->
                for root in [ "/lib"; "/lib64"; "/usr/lib"; "/usr/lib64" ] do
                    Expect.isTrue (Aot.linuxLibraryPath (root + "/arch/libc.so.6")) root

                for path in
                    [
                        "/proc/123/root/usr/lib/libc.so.6"
                        "/lib/../lib/libc.so.6"
                        "/usr/library/libc.so.6"
                    ] do
                    Expect.isFalse (Aot.linuxLibraryPath path) path)

            testCase "otool accepts dyld system dependencies and validates every entry" (fun () ->
                let binary = "/staging area/galatea"
                let header = binary + ":\n"

                let library path =
                    $"\t{path} (compatibility version 1.0.0, current version 2.0.0)\n"

                let valid =
                    header
                    + library "/usr/lib/libSystem.B.dylib"
                    + library "/System/Library/Frameworks/Metal.framework/Versions/A/Metal"
                    + library "/System/Library/Frameworks/Example Kit.framework/Versions/A/Example Kit"

                Aot.validateMachOLibraries binary valid

                for entry in
                    [
                        library "@rpath/libwgpu.dylib"
                        library "/usr/lib/../local/libfoo.dylib"
                        library "/System/Library/FrameworksOther/Foo"
                        "\t/usr/lib/libSystem.B.dylib\n"
                        "\n"
                    ] do
                    Expect.throwsT<InvalidOperationException>
                        (fun () -> Aot.validateMachOLibraries binary (valid + entry))
                        entry

                Expect.throwsT<InvalidOperationException>
                    (fun () -> Aot.validateMachOLibraries binary header)
                    "missing dependencies"

                Expect.throwsT<InvalidOperationException>
                    (fun () -> Aot.validateMachOLibraries binary (library "/usr/lib/a"))
                    "missing binary header")

            testCase "a rejected AOT candidate preserves the current binary and matching symbols" (fun () ->
                let root = Directory.CreateTempSubdirectory("galatea-aot-publish-")

                try
                    let destination = Path.Combine(root.FullName, "rid")

                    let name =
                        if OperatingSystem.IsWindows() then
                            "galatea.exe"
                        else
                            "galatea"

                    let binary = Path.Combine(destination, name)
                    let symbolsRoot = destination + "-symbols"

                    let publish (version: string) (delivery: string) =
                        let candidate = Path.Combine(delivery, name)
                        File.WriteAllText(candidate, version)

                        if not (OperatingSystem.IsWindows()) then
                            File.SetUnixFileMode(candidate, UnixFileMode.UserRead ||| UnixFileMode.UserExecute)

                        let dwarf =
                            Directory.CreateDirectory(Path.Combine(delivery, "Galatea.App.dSYM", "DWARF"))

                        File.WriteAllText(Path.Combine(dwarf.FullName, name), version)

                    let symbol version =
                        let digest =
                            SHA256.HashData(Encoding.UTF8.GetBytes(version: string))
                            |> Convert.ToHexStringLower

                        Path.Combine(symbolsRoot, digest, "Galatea.App.dSYM", "DWARF", name)

                    Aot.publishWith destination (publish "old") ignore

                    Expect.throwsT<InvalidOperationException>
                        (fun () -> Aot.publishWith destination (publish "new") (fun _ -> invalidOp "invalid binary"))
                        "candidate fails inspection"

                    Expect.equal (File.ReadAllText binary) "old" "published binary survives"
                    Expect.equal (File.ReadAllText(symbol "old")) "old" "its symbols survive"
                    Expect.isFalse (File.Exists(symbol "new")) "rejected symbols never reach the delivery tree"

                    Aot.publishWith destination (publish "new") ignore
                    Aot.publishWith destination (publish "new") ignore
                    Expect.equal (File.ReadAllText binary) "new" "a verified retry replaces the binary"
                    Expect.equal (File.ReadAllText(symbol "new")) "new" "new symbols match the binary"
                    Expect.equal (File.ReadAllText(symbol "old")) "old" "older binaries retain matching symbols"
                finally
                    root.Delete true)
        ]
