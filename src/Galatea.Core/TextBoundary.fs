namespace Galatea.Core

open System

module TextBoundary =
    /// A UTF-16 prefix never ends with an unmatched high surrogate, including at end of input.
    let prefix (limit: int) (text: string) : string =
        let mutable length = min limit text.Length

        while length > 0 && Char.IsHighSurrogate text[length - 1] do
            length <- length - 1

        text.Substring(0, length)

    let utf8PrefixLength (limit: int64) (text: string) : int =
        let mutable used = 0L
        let mutable length = 0
        let mutable runes = text.EnumerateRunes()

        while used < limit && runes.MoveNext() do
            let rune = runes.Current
            used <- used + int64 rune.Utf8SequenceLength

            if used <= limit then
                length <- length + rune.Utf16SequenceLength

        length
