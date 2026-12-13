namespace Galatea.Terminal

open System
open System.Buffers
open System.Globalization
open System.Text
open Wcwidth

/// The one width rule shared by layout, cursor placement, and output.
///
/// Text is measured by grapheme cluster, the unit a reader perceives as one
/// character. A cluster occupies the columns a grapheme-aware terminal draws:
/// two for wide and emoji-presentation characters, one for other visible
/// characters, and none when it has no visible base. A control character is
/// drawn as its visible Unicode control picture, one column wide, so terminal
/// input never reaches the output stream from displayed text.
module TextWidth =
    let private variationSelector16 = 0xFE0F

    let private isRegionalIndicator (rune: Rune) =
        rune.Value >= 0x1F1E6 && rune.Value <= 0x1F1FF

    let private isControl (rune: Rune) =
        rune.Value < 0x20 || (rune.Value >= 0x7F && rune.Value <= 0x9F)

    /// The visible replacement for a control character.
    let private controlPicture (rune: Rune) =
        if rune.Value < 0x20 then
            String(char (0x2400 + rune.Value), 1)
        elif rune.Value = 0x7F then
            "␡"
        else
            "�"

    // Single printable ASCII characters are most text; reuse their strings.
    let private ascii = Array.init 128 (fun code -> String(char code, 1))

    let private isPrintableAscii (text: string) start length =
        length = 1 && text[start] >= ' ' && text[start] < '\u007f'

    /// Visit each grapheme cluster as its start index and UTF-16 length.
    let clusters (text: string) =
        seq {
            let mutable index = 0

            while index < text.Length do
                let length = StringInfo.GetNextTextElementLength(text, index)
                yield struct (index, length)
                index <- index + length
        }

    let private runeAtStart (text: ReadOnlySpan<char>) =
        let mutable rune = Rune()
        let mutable consumed = 0

        if Rune.DecodeFromUtf16(text, &rune, &consumed) <> OperationStatus.Done then
            invalidArg "text" "The text starts with an invalid Unicode scalar."

        rune

    let private clusterSpan (text: ReadOnlySpan<char>) =
        if text.Length = 1 && text[0] >= ' ' && text[0] <= '~' then
            1
        else
            let first = runeAtStart text

            if isControl first then
                1
            elif isRegionalIndicator first then
                // A flag is a pair of regional indicators; a lone one is narrow.
                if
                    text.Length >= 4
                    && isRegionalIndicator (runeAtStart (text.Slice(first.Utf16SequenceLength)))
                then
                    2
                else
                    1
            elif
                text.Length > first.Utf16SequenceLength
                && text.Contains(char variationSelector16)
            then
                2
            else
                max 0 (UnicodeCalculator.GetWidth first)

    /// Columns occupied by the cluster `text[start .. start + length - 1]`.
    let cluster (text: string) start length =
        clusterSpan (text.AsSpan(start, length))

    /// The text a cell draws for the cluster, with controls made visible.
    let display (text: string) start length =
        if isPrintableAscii text start length then
            ascii[int text[start]]
        else
            let first = Rune.GetRuneAt(text, start)

            if isControl first then
                controlPicture first
            else
                text.Substring(start, length)

    /// Total columns of a UTF-16 span under this rule.
    let measureSpan (text: ReadOnlySpan<char>) =
        let nonAscii = text.IndexOfAnyExceptInRange(' ', '~')

        if nonAscii < 0 then
            text.Length
        else
            // The first non-ASCII scalar can join the last ASCII character.
            let mutable offset = max 0 (nonAscii - 1)
            let mutable width = offset

            while offset < text.Length do
                let remaining = text.Slice offset
                let length = StringInfo.GetNextTextElementLength remaining
                width <- width + clusterSpan (remaining.Slice(0, length))
                offset <- offset + length

            width

    let measure (text: string) = measureSpan (text.AsSpan())
