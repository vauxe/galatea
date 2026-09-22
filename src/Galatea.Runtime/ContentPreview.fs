namespace Galatea.Runtime

open System
open Galatea.Core

module ContentPreview =
    let text maximumBytes (value: string) =
        let bytes = Utf8.encode value

        if bytes.LongLength <= maximumBytes then
            value
        elif maximumBytes < 80L then
            ""
        else
            let side = int ((min maximumBytes (int64 Int32.MaxValue) - 80L) / 2L)
            let mutable startEnd = min side bytes.Length

            while startEnd > 0 && startEnd < bytes.Length && bytes[startEnd] &&& 0xC0uy = 0x80uy do
                startEnd <- startEnd - 1

            let mutable endStart = max startEnd (bytes.Length - side)

            while endStart < bytes.Length && bytes[endStart] &&& 0xC0uy = 0x80uy do
                endStart <- endStart + 1

            let prefix = Utf8.decode bytes[.. startEnd - 1]
            let suffix = Utf8.decode bytes[endStart..]
            prefix + $"\n[omitted bytes %d{startEnd}..%d{endStart}]\n" + suffix
