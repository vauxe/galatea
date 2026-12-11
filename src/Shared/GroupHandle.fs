namespace Galatea

open System
open System.Buffers

module internal GroupHandle =
    let private characters =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-".AsSpan())

    let isValid (value: string) =
        not (String.IsNullOrEmpty value)
        && value.Length <= 64
        && Char.IsAsciiLetterOrDigit value[0]
        && not (value.AsSpan().ContainsAnyExcept characters)
        && not (String.Equals(value, "all", StringComparison.OrdinalIgnoreCase))
