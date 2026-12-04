namespace Galatea.App.Common

open System.Text

module UnicodeText =

    let prefixUtf8Bytes maximum (text: string) =
        if int64 text.Length * 3L <= maximum then
            text
        else
            let mutable remaining = max 0L maximum
            let mutable offset = 0
            let mutable runes = text.EnumerateRunes()
            let mutable collecting = true

            while collecting && runes.MoveNext() do
                let rune = runes.Current
                let bytes = int64 rune.Utf8SequenceLength

                if bytes > remaining then
                    collecting <- false
                else
                    offset <- offset + rune.Utf16SequenceLength
                    remaining <- remaining - bytes

            if offset = text.Length then
                text
            else
                text.Substring(0, offset)

    let scalarCount (text: string) =
        let mutable count = 0
        let mutable runes = text.EnumerateRunes()

        while runes.MoveNext() do
            count <- count + 1

        count

    let prefixScalars count (text: string) =
        let mutable offset = 0
        let mutable seen = 0
        let mutable runes = text.EnumerateRunes()

        while seen < count && runes.MoveNext() do
            offset <- offset + runes.Current.Utf16SequenceLength
            seen <- seen + 1

        text.Substring(0, offset)
