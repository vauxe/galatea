module SqliteNative

open System
open System.IO
open System.Runtime.InteropServices

let build repo =
    let rid = RuntimeInformation.RuntimeIdentifier

    let output = Path.Combine(repo, "artifacts", "sqlite-native", rid)
    let buildDir = Path.Combine(output, "build")
    let run = TestProcess.runCommand repo "cmake"

    run
        [
            "-S"
            Path.Combine(repo, "tools", "Build", "Sqlite")
            "-B"
            buildDir
            "-DCMAKE_BUILD_TYPE=Release"
            if OperatingSystem.IsMacOS() then
                "-DCMAKE_OSX_DEPLOYMENT_TARGET=14.0"
        ]

    run [ "--build"; buildDir; "--config"; "Release" ]
    TestProcess.runCommand buildDir "ctest" [ "-C"; "Release"; "--output-on-failure" ]
    run [ "--install"; buildDir; "--config"; "Release"; "--prefix"; output ]
