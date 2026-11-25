namespace Galatea.Terminal

open System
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

    /// Columns occupied by the cluster `text[start .. start + length - 1]`.
    let cluster (text: string) start length =
        if isPrintableAscii text start length then
            1
        else
            let first = Rune.GetRuneAt(text, start)

            if isControl first then
                1
            elif isRegionalIndicator first then
                // A flag is a pair of regional indicators; a lone one is narrow.
                if
                    length >= 4
                    && isRegionalIndicator (Rune.GetRuneAt(text, start + first.Utf16SequenceLength))
                then
                    2
                else
                    1
            elif
                length > first.Utf16SequenceLength
                && text.IndexOf(char variationSelector16, start, length) >= 0
            then
                2
            else
                max 0 (UnicodeCalculator.GetWidth first)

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

    /// Total columns of a string under this rule.
    let measure (text: string) =
        let mutable offset = 0

        while offset < text.Length && text[offset] >= ' ' && text[offset] < '\u007f' do
            offset <- offset + 1

        if offset = text.Length then
            offset
        else
            // The first non-ASCII scalar can join the last ASCII character.
            offset <- max 0 (offset - 1)
            let mutable width = offset

            while offset < text.Length do
                let length = StringInfo.GetNextTextElementLength(text, offset)
                width <- width + cluster text offset length
                offset <- offset + length

            width
