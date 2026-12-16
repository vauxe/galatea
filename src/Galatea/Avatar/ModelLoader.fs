namespace Galatea.Avatar

open System
open System.IO

module ModelLoader =
    let load (path: string) =
        use input = File.OpenRead path
        let length = input.Length

        if length > Model.maximumFileBytes then
            raise (InvalidDataException "Avatar model exceeds 128 MiB.")

        let bytes = Array.zeroCreate<byte>(int length)
        input.ReadExactly bytes
        let magic = ReadOnlySpan bytes

        if magic.StartsWith("PMX "B) then
            Model.parsePmx path bytes
        elif magic.StartsWith("glTF"B) then
            VrmModel.parse bytes
        else
            raise (InvalidDataException "Expected PMX 2.0 or VRM 0.x GLB.")
