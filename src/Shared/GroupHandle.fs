namespace Galatea

open System
open System.Buffers

module internal GroupHandle =
    let pattern = @"^(?![aA][lL][lL](?![\s\S]))[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}(?![\s\S])"

    let private characters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan())

    let isValid (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length <= 64
        && Char.IsAsciiLetterOrDigit value[0]
        && not (value.AsSpan().ContainsAnyExcept characters)
        && not (String.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
