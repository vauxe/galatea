namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Terminal
open Galatea.Protocol

[<NoEquality; NoComparison>]
type internal PanelContent =
    {
        body: Element list
        footer: Element list
        hint: string option
        readers: Map<ReaderKey, TranscriptState>
    }

module internal PanelContent =
    let empty =
        {
            body = []
            footer = []
            hint = None
            readers = Map.empty
        }

    let elements content = { empty with body = content }
    let element content = elements [ content ]

    let combine first second =
        {
            body = first.body @ second.body
            footer = first.footer @ second.footer
            hint = second.hint |> Option.orElse first.hint
            readers =
                (first.readers, second.readers)
                ||> Map.fold (fun readers key reader -> readers.Add(key, reader))
        }

    type Builder() =
        member _.Yield(value: Element) = element value
        member _.Yield(value: PanelContent) = value
        member _.YieldFrom(values: Element list) = elements values
        member _.YieldFrom(value: PanelContent) = value
        member _.Zero() = empty
        member _.Combine(first, second) = combine first second
        member _.Delay(build) = build ()
        member _.Run(value) = value

        member _.For(values: 'a seq, build: 'a -> PanelContent) =
            Seq.fold (fun view value -> combine view (build value)) empty values

    let build = Builder()

[<NoEquality; NoComparison>]
type internal PreparedClientView =
    {
        element: Element
        readers: Map<ReaderKey, TranscriptState>
    }

[<NoEquality; NoComparison>]
type internal PanelRenderFrame =
    {
        state: ClientSnapshot
        panel: ClientPanel
        request: Request option
        terminalLink: string option
        width: int
        height: int
        palette: TerminalPalette
        dispatch: ClientAction -> unit
    }
