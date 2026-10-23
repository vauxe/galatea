namespace Galatea.App

/// Turns a failed result into an exception at a boundary that reports exceptions.
/// Error types define their readable text with StructuredFormatDisplay.
module internal Failures =
    let describe (error: 'error) =
        match box error with
        | :? string as text -> text
        | _ -> sprintf "%A" error

    let require result =
        match result with
        | Ok value -> value
        | Error error -> invalidOp (describe error)
