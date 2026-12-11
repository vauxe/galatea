module Galatea.Build.ProtocolCodecsTests

open System.IO
open System.Text
open Expecto

let tests =
    testList
        "unit.protocol codec generation"
        [
            testCase "source reproduces the checked-in codecs byte for byte" (fun () ->
                let path =
                    Path.Combine(__SOURCE_DIRECTORY__, "../../src/Galatea.Protocol/Protocol/ProtocolCodecs.fs")

                let checkedIn = File.ReadAllBytes path
                let rendered = Encoding.UTF8.GetBytes(ProtocolCodecsGen.render ())

                Expect.isTrue
                    (checkedIn = rendered)
                    "ProtocolCodecs.fs differs from the generated source. Run dotnet run --project tools/Build -- --target protocol-codecs.")
        ]
