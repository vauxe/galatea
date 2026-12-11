namespace Galatea.Tui

open Galatea.Core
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

type internal FieldSpec<'id> =
    {
        id: 'id
        label: string
        input: DetailInput
    }

module internal DetailForms =
    let text id label =
        {
            id = id
            label = label
            input = DetailInput.Text
        }

    let multiline id label =
        { text id label with
            input = DetailInput.Multiline
        }

    let path id label =
        { text id label with
            input = DetailInput.Path
        }

    let choice id label choices =
        { text id label with
            input = DetailInput.Choices choices
        }

    let options values =
        values |> List.map (fun value -> value, value)

    let toggle id label =
        choice id label (options [ "false"; "true" ])

    let raw value = defaultArg value ""
    let mapRaw value project = value |> Option.map project |> raw
    let bindRaw value project = value |> Option.bind project |> raw
    let boolText value = if value then "true" else "false"
    let optional value = if value = "" then None else Some value
    let listText = Option.defaultValue [] >> String.concat "\n"

    let lines (value: string) =
        value.ReplaceLineEndings("\n").Split('\n') |> Array.toList

    let entries value =
        lines value |> List.map _.Trim() |> List.filter ((<>) "")

    let modes = [ PermissionMode.Default; PermissionMode.Plan; PermissionMode.Bypass ]

    let policies =
        [ EscalationPolicy.Auto; EscalationPolicy.Ask; EscalationPolicy.Deny ]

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
        [
            choice
                (field ToolSelectionField.Mode)
                "Allowed tools"
                [
                    ToolsMode.All.key, "Default"
                    ToolsMode.List.key, "Explicit list (empty for chat only)"
                ]
            multiline (field ToolSelectionField.Names) "Tool names · one per line"
        ]

    let toolsValues field tools =
        let mode =
            if Option.isSome tools then
                ToolsMode.List
            else
                ToolsMode.All

        [
            field ToolSelectionField.Mode, mode.key
            field ToolSelectionField.Names, listText tools
        ]

    let toolsLabel =
        function
        | None -> "Default"
        | Some [] -> "Chat only"
        | Some tools -> $"{(List.length tools)} selected"

    let tools field read =
        match ToolsMode.read (read (field ToolSelectionField.Mode)) with
        | ToolsMode.All -> None
        | ToolsMode.List -> Some(entries (read (field ToolSelectionField.Names)))

    let toolsVisible field read id =
        id <> field ToolSelectionField.Names
        || ToolsMode.read (read (field ToolSelectionField.Mode)) = ToolsMode.List

    let seedValues values (panel: ClientPanel) =
        let editors =
            values
            |> List.map (fun (id, value) -> FormField.Detail id, TextEditor value)
            |> Map.ofList

        ClientPanel.withEditors editors panel

    let read panel id =
        ClientEditors.pageText panel (FormField.Detail id) ""

    let private pf = ConfigFieldId.Profile

    let profileFields isNew =
        [
            if isNew then
                text (pf ProfileField.Name) "Name"
            text (pf ProfileField.DisplayName) "Display name"
            text (pf ProfileField.Provider) "Provider"
            text (pf ProfileField.Model) "Model"
            text (pf ProfileField.ReasoningEffort) "Reasoning effort"
            choice (pf ProfileField.PermissionMode) "Permission mode" (("", "Inherit") :: modeChoices)
            choice
                (pf ProfileField.Escalation)
                "Escalation policy"
                (("", "Inherit") :: (policies |> List.map (fun policy -> policy.key, policy.key)))
            yield! toolsFields ConfigFieldId.ProfileTools
            choice (pf ProfileField.RawPrompt) "Raw prompt" (("", "Inherit") :: options [ "false"; "true" ])
            multiline (pf ProfileField.SystemPrompt) "System prompt"
        ]

    let profileValues (profile: Profile option) =
        let readText = bindRaw profile

        [
            if profile.IsNone then
                pf ProfileField.Name, ""
            pf ProfileField.DisplayName, readText _.display_name
            pf ProfileField.Provider, readText _.provider
            pf ProfileField.Model, readText _.model
            pf ProfileField.ReasoningEffort, readText _.reasoning_effort
            pf ProfileField.PermissionMode, readText (_.permission_mode >> Option.map _.key)
            pf ProfileField.Escalation, readText (_.escalation >> Option.map _.key)
            yield! toolsValues ConfigFieldId.ProfileTools (profile |> Option.bind _.tools)
            pf ProfileField.RawPrompt, readText (_.raw_prompt >> Option.map boolText)
            pf ProfileField.SystemPrompt, mapRaw profile _.system_prompt
        ]

    let profile original read =
        let field = read << pf
        let optionalField = field >> optional

        {
            name = original |> Option.defaultWith (fun () -> field ProfileField.Name)
            display_name = optionalField ProfileField.DisplayName
            provider = optionalField ProfileField.Provider
            model = optionalField ProfileField.Model
            reasoning_effort = optionalField ProfileField.ReasoningEffort
            permission_mode = PermissionMode.tryOfKey (field ProfileField.PermissionMode)
            escalation = EscalationPolicy.tryOfKey (field ProfileField.Escalation)
            tools = tools ConfigFieldId.ProfileTools read
            raw_prompt = optionalField ProfileField.RawPrompt |> Option.map ((=) "true")
            system_prompt = field ProfileField.SystemPrompt
        }
        |> Profile.validate

module internal GroupForms =
    open DetailForms

    let private cf = GroupField.Group
    let private mf = GroupField.Member

    let groupFields managing =
        [
            text (cf GroupHeaderField.Title) "Title"
            if managing then
                toggle (cf GroupHeaderField.Archived) "Archived"
        ]

    let groupSeed (snapshot: GroupSnapshot) =
        [
            cf GroupHeaderField.Title, snapshot.title
            cf GroupHeaderField.Archived, boolText snapshot.archived
        ]

    let read panel id =
        ClientEditors.pageText panel (FormField.Group id) ""

    let groupValues panel =
        (read panel (cf GroupHeaderField.Title)).Trim(), read panel (cf GroupHeaderField.Archived) = "true"

    let groupMemberSeed index handle role workdir =
        [
            mf (index, GroupMemberField.Handle), handle
            mf (index, GroupMemberField.RolePrompt), role
            mf (index, GroupMemberField.Workspace), "dir_rw"
            mf (index, GroupMemberField.Coordinator), "false"
            mf (index, GroupMemberField.Workdir), workdir
        ]

    let memberLabel role (workspace: GroupWorkspace) =
        (if role then " · Coordinator" else "")
        + " · "
        + workspace.key.Replace('_', ' ')

    let groupProfile index (profile: Profile) =
        [ mf (index, GroupMemberField.RolePrompt), profile.system_prompt ]

    let groupMember index panel : GroupPresetMember * string option =
        let value key = read panel (mf (index, key))
        let optionalValue = value >> optional

        let workspace = value GroupMemberField.Workspace |> GroupEditorModel.workspace

        {
            handle = (value GroupMemberField.Handle).Trim()
            role_prompt = optionalValue GroupMemberField.RolePrompt
            profile = optionalValue GroupMemberField.Profile
            is_coordinator = value GroupMemberField.Coordinator = "true"
            workspace = workspace
            provider = optionalValue GroupMemberField.Provider
            model = optionalValue GroupMemberField.Model
            reasoning_effort =
                optionalValue GroupMemberField.Effort
                |> Option.map Change.Set
                |> Option.defaultValue Change.Keep
        },
        (if workspace = GroupWorkspace.None then
             None
         else
             (value GroupMemberField.Workdir).Trim() |> optional)
