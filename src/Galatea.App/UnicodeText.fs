namespace Galatea.App

open System.Text

module UnicodeText =

    let scalarCount (text: string) =
        let mutable offset = 0
        let mutable count = 0

        while offset < text.Length do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            count <- count + 1

        count

    let prefixScalars count (text: string) =
        let target = max 0 count
        let mutable offset = 0
        let mutable seen = 0

        while offset < text.Length && seen < target do
            let scalar = Rune.GetRuneAt(text, offset)
            offset <- offset + scalar.Utf16SequenceLength
            seen <- seen + 1

        text.Substring(0, offset)
