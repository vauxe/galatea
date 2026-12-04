namespace Galatea.Avatar

[<RequireQualifiedAccess>]
type CellDisplay =
    | Chars
    | Pixel
    | Braille

    member this.Key =
        match this with
        | CellDisplay.Chars -> "chars"
        | CellDisplay.Pixel -> "pixel"
        | CellDisplay.Braille -> "braille"

    static member Ordered = [ CellDisplay.Chars; CellDisplay.Pixel; CellDisplay.Braille ]

    member this.Next =
        let modes = CellDisplay.Ordered
        let index = List.findIndex ((=) this) modes
        modes[(index + 1) % modes.Length]

[<RequireQualifiedAccess>]
type StageColor =
    | Color
    | Mono

    member this.Key =
        match this with
        | StageColor.Color -> "color"
        | StageColor.Mono -> "mono"

    static member Ordered = [ StageColor.Color; StageColor.Mono ]

    member this.Next =
        match this with
        | StageColor.Color -> StageColor.Mono
        | StageColor.Mono -> StageColor.Color

    static member Parse(value: string) =
        match value.ToLowerInvariant() with
        | "color" -> Ok StageColor.Color
        | "mono" -> Ok StageColor.Mono
        | _ -> Error "color: Use color or mono."
