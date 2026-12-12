namespace Galatea.Tui

open System
open System.Globalization
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

open FormWidgets

module internal ConfigDetailPanel =
    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let private select frame = PanelMsg.SelectRow >> send frame

    let private collection (frame: PanelRenderFrame) selected collection (settings: SettingsSnapshot) =
        let entry id label value detail =
            id, (label, plain value), fun () -> action frame (DetailAction.Open detail)

        let reloadPending = collection = SettingsCollection.Mcp && settings.restart_required

        let groups =
            match collection with
            | SettingsCollection.Providers ->
                [
                    "Configured providers",
                    [
                        for KeyValue(name, provider) in SettingFields.providers settings.config do
                            let status =
                                match settings.provider_readiness.TryFind name with
                                | Some info -> (if info.credential_present then "✓ " else "! ") + info.status
                                | None -> "! Readiness unknown"

                            entry
                                ("provider:" + name)
                                name
                                (provider.kind.key + " · " + status)
                                (SettingsDetail.Provider(Some name))
                    ]
                    "+ Add provider",
                    [
                        for preset in Galatea.App.Common.ProviderPresets.all ->
                            entry ("preset:" + preset.name) preset.label "" (SettingsDetail.AddProvider preset)
                    ]
                ]
            | SettingsCollection.Mcp ->
                [
                    "",
                    [
                        for index, mount in ConfigForms.mounts settings.config |> List.indexed do
                            entry
                                (string<int> index)
                                mount.prefix
                                (if mount.url.IsSome then "http" else "stdio")
                                (SettingsDetail.Mount(Some index))
                        entry "add" "+ Add MCP mount" "" (SettingsDetail.Mount None)
                    ]
                ]
            | SettingsCollection.Hooks ->
                [
                    for group, label in ConfigForms.hookGroups ->
                        label,
                        [
                            for index, hook in ConfigForms.hookList group settings.config |> List.indexed do
                                entry
                                    (group.key + ":" + string<int> index)
                                    hook.command
                                    label
                                    (SettingsDetail.Hook(group, Some index))
                            entry
                                (group.key + ":add")
                                ("+ Add " + label.ToLowerInvariant() + " hook")
                                ""
                                (SettingsDetail.Hook(group, None))
                        ]
                ]

        PanelContent.build {
            if reloadPending then
                yield blastRadiusBanner frame.palette "Saved MCP mounts are pending. Use /reload to apply them."

            let listFrame =
                { frame with
                    height = if reloadPending then frame.height - 1 else frame.height
                }

            yield
                groups
                |> flattenMenuGroups
                |> renderGroupedMenuList
                    listFrame
                    PanelList.ConfigCollection
                    selected
                    (select frame)
                    (standardListHeight listFrame)
                    id

            yield menuHint "↑↓ move · Enter open"
        }

    let settings (frame: PanelRenderFrame) (local: ConfigDetailModel) =
        let detail, settings = local.detail, frame.state.conversationDefaults
        let view = ClientState.conversation frame.state

        match detail with
        | SettingsDetail.Collection target ->
            settings
            |> Option.map (collection frame local.selected target)
            |> Option.defaultValue PanelContent.empty
        | SettingsDetail.SessionProfile _ when frame.request.IsSome ->
            PanelContent.build { yield mutedNote frame "Loading profiles…" }
        | SettingsDetail.SessionProfile [] when
            frame.panel.notice
            |> Option.exists (function
                | PanelNotice.Attention _ -> true
                | _ -> false)
            ->
            PanelContent.empty
        | SettingsDetail.SessionProfile names ->
            PanelContent.build {
                let activate name =
                    fun () -> action frame (DetailAction.SetSessionProfile name)

                yield
                    renderList
                        frame
                        PanelList.ConfigCollection
                        local.selected
                        (select frame)
                        (standardListHeight frame)
                        None
                        [
                            "", "None", activate None
                            for name in names do
                                name,
                                (if view.setup.profile = Some name then
                                     name + " · ✓"
                                 else
                                     name),
                                activate (Some name)
                        ]

                yield menuHint "↑↓ select · Enter open"
            }
        | _ ->
            let actions =
                match detail with
                | SettingsDetail.TokenBudget ->
                    [
                        renderButton frame "detail:clear-budget" "Clear limit" (fun () ->
                            renderChangePage
                                frame
                                (PanelAction.SetFieldText(FormField.Detail ConfigFieldId.TokenBudget, "0"))

                            action frame DetailAction.Save)
                    ]
                | SettingsDetail.Model _ -> [ command frame "detail:clear" "Clear model" DetailAction.ClearModel ]
                | SettingsDetail.Provider _
                | SettingsDetail.AddProvider _ ->
                    let read = DetailForms.read frame.panel

                    [
                        match settings with
                        | Some settings when ConfigForms.providerKind read = Galatea.App.Common.ProviderKind.ChatGpt ->
                            let label =
                                match
                                    ConfigForms.savedChatGpt frame.state.defaultChatGptAuthPath detail settings read
                                with
                                | Some name when
                                    settings.provider_readiness.TryFind name |> Option.exists _.credential_present
                                    ->
                                    "Manage ChatGPT sign-in"
                                | Some _ -> "Sign in with ChatGPT"
                                | None -> "Save and sign in"

                            command frame "detail:chatgpt" label DetailAction.ChatGptSignIn
                        | _ -> ()
                        match detail with
                        | SettingsDetail.Provider(Some name) ->
                            command frame "detail:delete" "Delete provider" (DetailAction.RemoveProvider name)
                        | _ -> ()
                    ]
                | SettingsDetail.Mount(Some index) ->
                    [
                        command frame "detail:delete" "Delete mount" (DetailAction.RemoveMount index)
                    ]
                | SettingsDetail.Hook(group, Some index) ->
                    [
                        if index > 0 then
                            command frame "detail:up" "Move up" (DetailAction.MoveHook(group, index, -1))
                        if
                            settings
                            |> Option.exists (fun snapshot ->
                                index + 1 < (ConfigForms.hookList group snapshot.config).Length)
                        then
                            command frame "detail:down" "Move down" (DetailAction.MoveHook(group, index, 1))
                        command frame "detail:delete" "Delete hook" (DetailAction.RemoveHook(group, index))
                    ]
                | _ -> []

            let read = DetailForms.read frame.panel

            PanelContent.build {
                match detail, settings with
                | SettingsDetail.Mount index, Some snapshot when
                    frame.request.IsNone && read (ConfigFieldId.Mount MountField.Transport) = "http"
                    ->
                    let headers =
                        ConfigForms.savedMount index snapshot.config
                        |> Option.bind _.headers
                        |> Option.defaultValue []

                    if not headers.IsEmpty then
                        yield mutedNote frame $"Custom headers ({headers.Length}) · edit in config.json"
                | _ -> ()

                yield
                    ConfigFormView.form
                        frame
                        (ConfigForms.visible detail read)
                        (ConfigForms.fieldsFor settings read detail)
                        actions
            }

    let presentation frame (local: ConfigDetailModel) =
        let detail = local.detail

        let title =
            match detail with
            | SettingsDetail.Collection collection -> collection.label
            | SettingsDetail.Hook(group, _) -> group.key + " hooks"
            | SettingsDetail.Provider name -> defaultArg name "New provider"
            | SettingsDetail.AddProvider preset -> "Add " + preset.label
            | SettingsDetail.Mount _ -> "MCP mount"
            | SettingsDetail.Model false -> "Default model"
            | SettingsDetail.Model true -> "Classifier model"
            | SettingsDetail.SessionEffort -> "Session reasoning effort"
            | SettingsDetail.TokenBudget -> "Token budget"
            | SettingsDetail.Rules -> "Permission rules"
            | SettingsDetail.Shell -> "Shell pass_env"
            | SettingsDetail.SessionProfile _ -> "Choose a profile"
            | SettingsDetail.Instructions -> "Draft instructions"

        let shortcuts bindings =
            match detail with
            | SettingsDetail.SessionProfile _
            | SettingsDetail.Collection _ -> ()
            | _ -> TerminalKeys.bind bindings "Ctrl+S" (fun () -> action frame DetailAction.Save)

        settings frame local
        |> PanelWidgets.present (PanelHeader.Title(title, "")) "" shortcuts

module internal BackdropDimPanel =
    let presentation frame =
        let field = FormField.BackdropDim
        let editor = ClientEditors.pageEditor frame.panel field ""

        let save () =
            renderDispatch frame ClientAction.SubmitBackdropDim

        let change next =
            renderChangePage frame (PanelAction.SetField(field, next))

        let step delta () =
            let current =
                match Int32.TryParse(editor.Text, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                | true, value -> Math.Clamp(value, 0, 100)
                | _ -> ClientState.backdropDim frame.state

            change (editor.Replace(string<int>(Math.Clamp(current + delta, 0, 100))))

        PanelContent.build {
            renderEditorRowWith
                true
                frame
                (Some save)
                (entryKey frame.panel field)
                false
                "Percent (0–100)"
                ""
                editor
                change
                (fun bindings ->
                    bindings.Bind(KeyPress.Of Key.Left, step -5)
                    bindings.Bind(KeyPress.Of Key.Right, step 5))
        }
        |> PanelWidgets.present (PanelHeader.Title("Backdrop dim", "")) "←→ step · Enter/Ctrl+S save" (fun bindings ->
            TerminalKeys.bind bindings "Ctrl+S" save)
