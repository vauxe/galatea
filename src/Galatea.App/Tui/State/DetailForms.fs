namespace Galatea.Tui

open System
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type internal DetailInput =
    | Text
    | Multiline
    | Choices of (string * string) list
    | Path

type internal DetailFieldSpec =
    { id: DetailFieldId
      label: string
      input: DetailInput }

module internal DetailForms =
    let text id label =
        { id = id
          label = label
          input = DetailInput.Text }

    let multiline id label =
        { text id label with
            input = DetailInput.Multiline }

    let path id label =
        { text id label with
            input = DetailInput.Path }

    let choice id label choices =
        { text id label with
            input = DetailInput.Choices choices }

    let options values =
        values |> List.map (fun value -> value, value)

    let toggle id label =
        choice id label (options [ "false"; "true" ])

    let raw value = defaultArg value ""
    let boolText value = if value then "true" else "false"
    let optional value = if value = "" then None else Some value
    let listText = Option.defaultValue [] >> String.concat "\n"

    let lines (value: string) =
        value.ReplaceLineEndings("\n").Split('\n') |> Array.toList

    let entries value =
        lines value |> List.map _.Trim() |> List.filter ((<>) "")

    let modes =
        [ SessionPermissionMode.Auto
          SessionPermissionMode.Ask
          SessionPermissionMode.Plan
          SessionPermissionMode.Bypass ]

    let modeChoices = modes |> List.map (fun mode -> mode.key, mode.key)

    [<RequireQualifiedAccess>]
    type private ToolsMode =
        | All
        | List

        member this.key =
            match this with
            | ToolsMode.All -> "all"
            | ToolsMode.List -> "list"

        static member read value =
            if value = ToolsMode.List.key then
                ToolsMode.List
            else
                ToolsMode.All

    let toolsFields field =
        [ choice
              (field ToolSelectionField.Mode)
              "Allowed tools"
              [ ToolsMode.All.key, "Default"
                ToolsMode.List.key, "Explicit list (empty for chat only)" ]
          multiline (field ToolSelectionField.Names) "Tool names · one per line" ]

    let toolsValues field tools =
        let mode =
            if Option.isSome tools then
                ToolsMode.List
            else
                ToolsMode.All

        [ field ToolSelectionField.Mode, mode.key
          field ToolSelectionField.Names, listText tools ]

    let toolsLabel =
        function
        | None -> "Default"
        | Some [] -> "Chat only"
        | Some tools -> sprintf "%d selected" (List.length tools)

    let tools field read =
        match ToolsMode.read (read (field ToolSelectionField.Mode)) with
        | ToolsMode.All -> None
        | ToolsMode.List -> Some(entries (read (field ToolSelectionField.Names)))

    let toolsVisible field read id =
        id <> field ToolSelectionField.Names
        || ToolsMode.read (read (field ToolSelectionField.Mode)) = ToolsMode.List

    let seedValues values (panel: ClientPanel) =
        { panel with
            editors =
                values
                |> List.map (fun (id, value) -> PanelField.Detail id, TextEditor value)
                |> Map.ofList }

    let mergeValues values (panel: ClientPanel) =
        { panel with
            editors =
                (panel.editors, values)
                ||> List.fold (fun editors (id, value) -> Map.add (PanelField.Detail id) (TextEditor value) editors) }

    let read panel id =
        ClientEditors.pageText panel (PanelField.Detail id) ""

    let private pf = DetailFieldId.Profile
    let private cf = DetailFieldId.Channel
    let private mf = DetailFieldId.ChannelMember

    let profileFields isNew =
        [ if isNew then
              text (pf ProfileField.Name) "Name"
          text (pf ProfileField.DisplayName) "Display name"
          text (pf ProfileField.Provider) "Provider"
          text (pf ProfileField.Model) "Model"
          text (pf ProfileField.ReasoningEffort) "Reasoning effort"
          choice (pf ProfileField.PermissionMode) "Permission mode" (("", "Inherit") :: modeChoices)
          yield! toolsFields DetailFieldId.ProfileTools
          choice (pf ProfileField.RawPrompt) "Raw prompt" (("", "Inherit") :: options [ "false"; "true" ])
          multiline (pf ProfileField.SystemPrompt) "System prompt" ]

    let profileValues (profile: Profile option) =
        [ if profile.IsNone then
              pf ProfileField.Name, ""
          pf ProfileField.DisplayName, (profile |> Option.bind _.display_name |> raw)
          pf ProfileField.Provider, (profile |> Option.bind _.provider |> raw)
          pf ProfileField.Model, (profile |> Option.bind _.model |> raw)
          pf ProfileField.ReasoningEffort, (profile |> Option.bind _.reasoning_effort |> raw)
          pf ProfileField.PermissionMode, (profile |> Option.bind _.permission_mode |> Option.map _.key |> raw)
          yield! toolsValues DetailFieldId.ProfileTools (profile |> Option.bind _.tools)
          pf ProfileField.RawPrompt, (profile |> Option.bind _.raw_prompt |> Option.map boolText |> raw)
          pf ProfileField.SystemPrompt, (profile |> Option.map _.system_prompt |> raw) ]

    let profile original read =
        { name = original |> Option.defaultWith (fun () -> read (pf ProfileField.Name))
          display_name = optional (read (pf ProfileField.DisplayName))
          provider = optional (read (pf ProfileField.Provider))
          model = optional (read (pf ProfileField.Model))
          reasoning_effort = optional (read (pf ProfileField.ReasoningEffort))
          permission_mode = SessionPermissionMode.tryOfKey (read (pf ProfileField.PermissionMode))
          tools = tools DetailFieldId.ProfileTools read
          raw_prompt = optional (read (pf ProfileField.RawPrompt)) |> Option.map ((=) "true")
          system_prompt = read (pf ProfileField.SystemPrompt) }
        |> Profile.validate

    let channelFields managing =
        [ text (cf ChannelField.Title) "Title"
          choice (cf ChannelField.Mode) "Mode" [ "mention", "Mention"; "banter", "Banter" ]
          if managing then
              toggle (cf ChannelField.Archived) "Archived" ]

    let channelSeed (snapshot: RoomSnapshot) =
        [ cf ChannelField.Title, snapshot.title
          cf ChannelField.Mode, snapshot.mode.key
          cf ChannelField.Archived, boolText snapshot.archived ]

    let channelValues panel =
        RoomMode.parse (read panel (cf ChannelField.Mode))
        |> Result.map (fun mode ->
            (read panel (cf ChannelField.Title)).Trim(), mode, read panel (cf ChannelField.Archived) = "true")

    let roomMemberSeed index handle role chatOnly workdir =
        [ mf (index, ChannelMemberField.Handle), handle
          mf (index, ChannelMemberField.RolePrompt), role
          mf (index, ChannelMemberField.ChatOnly), boolText chatOnly
          mf (index, ChannelMemberField.Workdir), if chatOnly then "" else workdir ]

    let roomProfile index (profile: Profile) =
        [ mf (index, ChannelMemberField.RolePrompt), profile.system_prompt ]

    let roomMember index panel =
        let value key = read panel (mf (index, key))
        let chatOnly = value ChannelMemberField.ChatOnly = "true"

        RoomMemberSpec.InlineAgent
            { handle = (value ChannelMemberField.Handle).Trim()
              role_prompt = value ChannelMemberField.RolePrompt |> optional
              profile = None
              chat_only = chatOnly
              workdir =
                if chatOnly then
                    None
                else
                    (value ChannelMemberField.Workdir).Trim() |> optional
              provider = None
              model = None
              reasoning_effort = None }
