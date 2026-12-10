namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Terminal

module internal EmptyEditor =
    let value = TextEditor()

[<Struct>]
type PanelId = PanelId of int64

[<Struct>]
type PanelKeyScope =
    {
        id: PanelId
    }

    member this.key local =
        let (PanelId id) = this.id
        "p" + id.ToString(CultureInfo.InvariantCulture) + ":" + local

module PanelKeyScope =
    let tryOwner (key: string) =
        let separator = key.IndexOf ':'

        if separator > 1 && key[0] = 'p' then
            match Int64.TryParse(key.AsSpan(1, separator - 1), NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, id -> Some(PanelId id)
            | _ -> None
        else
            None

[<RequireQualifiedAccess>]
type PanelSurface =
    | Fullscreen
    | Sheet
    | Dock of compactMaxRows: int option

[<RequireQualifiedAccess>]
type TranscriptOverlay =
    | Preserve
    | Cover
    | GhostAfter of targetItemId: string

type PanelMeta =
    {
        destructive: bool
        transcriptOverlay: TranscriptOverlay
        browsing: bool
    }

module PanelMeta =
    let standard =
        {
            destructive = false
            transcriptOverlay = TranscriptOverlay.Preserve
            browsing = true
        }

    let internal covered =
        { standard with
            transcriptOverlay = TranscriptOverlay.Cover
        }

type PanelFocusRequest = { scope: PanelKeyScope; local: string }
