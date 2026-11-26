namespace Galatea.Tui

open System
open System.Globalization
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

    let channelFields managing defaultTtl =
        [ text (cf ChannelField.Title) "Title"
          let range = "Relay budget (1–" + string<int> ChannelLimits.maximumTtl

          let label =
              defaultTtl
              |> Option.map (fun value -> range + ", default " + string<int> value)
              |> Option.defaultValue range

          text (cf ChannelField.Ttl) (label + ")")

          if managing then
              toggle (cf ChannelField.Archived) "Archived" ]

    let channelSeed (snapshot: ChannelSnapshot option) =
        [ cf ChannelField.Title, (snapshot |> Option.map _.title |> raw)
          cf ChannelField.Ttl, (snapshot |> Option.map _.ttl_budget |> Option.map string<int> |> raw)
          for channel in Option.toList snapshot do
              cf ChannelField.Archived, boolText channel.archived ]

    let channelMemberFields source =
        [ match source with
          | ChannelMemberSource.Human -> text (mf ChannelMemberField.Handle) "Human handle"
          | ChannelMemberSource.Session ->
              text (mf ChannelMemberField.Session) "Open root Session ID"
              text (mf ChannelMemberField.Handle) "Handle (optional)"
          | ChannelMemberSource.Profile ->
              text (mf ChannelMemberField.Profile) "Profile"
              path (mf ChannelMemberField.Workdir) "Working directory"
              text (mf ChannelMemberField.Handle) "Handle (optional)"
              text (mf ChannelMemberField.Provider) "Provider override"
              text (mf ChannelMemberField.Model) "Model override"
              text (mf ChannelMemberField.Effort) "Reasoning effort override" ]

    let channelMemberSeed source workdir =
        if source = ChannelMemberSource.Profile then
            [ mf ChannelMemberField.Workdir, workdir ]
        else
            []

    let channelValues defaultTtl panel =
        result {
            let! title = ChannelLimits.title ((read panel (cf ChannelField.Title)).Trim())

            let! ttl =
                let budget = read panel (cf ChannelField.Ttl)

                match defaultTtl, System.String.IsNullOrWhiteSpace budget with
                | Some value, true -> Ok value
                | _ ->
                    match Int32.TryParse(budget, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                    | true, value -> ChannelLimits.ttl value
                    | _ ->
                        Error(
                            "Relay budget must be an integer between 1 and "
                            + string<int> ChannelLimits.maximumTtl
                            + "."
                        )

            return title, ttl, read panel (cf ChannelField.Archived) = "true"
        }

    let channelMember source panel (sessions: Map<string, SessionSnapshot>) =
        let value key = (read panel (mf key)).Trim()
        let handle = value ChannelMemberField.Handle |> optional

        result {
            for name in Option.toList handle do
                let! _ = CollaborationChecks.handle "Handle" name
                ()

            match source with
            | ChannelMemberSource.Human ->
                let! name = handle |> ofOption "Enter a human handle."
                return ChannelMemberSpec.Human name
            | ChannelMemberSource.Session ->
                let sid = value ChannelMemberField.Session

                let openRoot =
                    sessions.TryFind sid
                    |> Option.exists (fun s -> s.parent.IsNone && s.state <> SessionRunState.Closed)

                do! check openRoot "Choose an open root Session."
                return ChannelMemberSpec.Session(sid, handle)
            | ChannelMemberSource.Profile ->
                let! name = CollaborationChecks.profileName "Profile" (value ChannelMemberField.Profile)
                let directory = value ChannelMemberField.Workdir
                do! check (System.IO.Path.IsPathFullyQualified directory) "Choose a working directory."

                let provider, model, effort =
                    value ChannelMemberField.Provider |> optional,
                    value ChannelMemberField.Model |> optional,
                    value ChannelMemberField.Effort |> optional

                do! RequestChecks.modelOptions provider model effort
                return ChannelMemberSpec.Profile(name, directory, handle, provider, model, effort)
        }
