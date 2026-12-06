namespace Galatea.App.Common

module ModelWindows =
    let fallback = 128_000L
    let defaultOutput = 8_192L

    let officialDefault kind endpoint model =
        ModelRegistry.window kind endpoint model |> Option.defaultValue fallback
