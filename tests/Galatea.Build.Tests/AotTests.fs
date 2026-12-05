module Galatea.Build.AotTests

open System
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
        ]
