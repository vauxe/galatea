namespace Galatea.Tui

open System
open System.Collections.Generic
open System.Text.Json
open Galatea.Terminal
open Galatea.Protocol

module internal FocusTarget =
    let inRegion (region: FocusRegion) (target: FocusTarget) = target.Region = region.key

    let isRegionStart (region: FocusRegion) (target: FocusTarget) =
        target.Region = region.key
        && (region <> FocusRegion.Composer || target.IsEditor)

module internal Ui =
    let inRegion (region: FocusRegion) (element: Element) = Ui.region region.key element
    let composerKey (control: ComposerControl) (element: Element) = Ui.key control.key element

    /// A one-row input whose prompt uses the accent color.
    let lineInput (palette: TerminalPalette) prompt (editor: TextEditor) onChange =
        {
            Editor = editor
            OnChange = onChange
            Prompt = prompt
            PromptStyle = TerminalTheme.foreground palette.Accent
            ShowPlaceholderWhenFocused = false
            Placeholder = ""
            Wrap = false
            Multiline = false
            MinimumRows = 1
            MaximumRows = 1
        }

[<AutoOpen>]
module internal ElementExtensions =
    type Element with
        member this.FixedHeight(rows: int) = Ui.fixedHeight rows this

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

module internal PanelControls =
    let button key label activate =
        Ui.button label activate |> Ui.key key |> Ui.bind TerminalKeys.configureControl

    let confirmationButtons key first second =
        [ first; second ]
        |> List.map (fun (id, label, activate) -> button (key id) label activate)
        |> Ui.flow
