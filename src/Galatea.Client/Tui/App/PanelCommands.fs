namespace Galatea.Tui

module internal PanelCommands =
    let config =
        function
        | SettingsMsg.Step(field, delta) -> ClientAction.StepSetting(field, delta)
        | SettingsMsg.Choose field -> ClientAction.OpenSettingChoice field
        | SettingsMsg.BrowsePath field -> ClientAction.BrowseSetting field
        | SettingsMsg.OpenDetail detail -> ClientAction.Detail(DetailAction.Open detail)
        | SettingsMsg.OpenModelPicker -> ClientAction.OpenModelSettings
        | SettingsMsg.OpenTools -> ClientAction.BrowseTools
        | SettingsMsg.OpenSetup -> ClientAction.OpenSetup

    let backdropDim BackdropDimMsg.Save = ClientAction.SubmitBackdropDim

    let modelPicker =
        function
        | ModelPickerMsg.Edit action -> ClientAction.ModelPicker action
        | ModelPickerMsg.Setup -> ClientAction.OpenSetup
        | ModelPickerMsg.Advanced -> ClientAction.Detail(DetailAction.Open(SettingsDetail.Model false))
        | ModelPickerMsg.Refresh -> ClientAction.RefreshAvailableModels

    let tools =
        function
        | ToolsMsg.Search -> ClientAction.SearchCapabilities
        | ToolsMsg.More(query, cursor) -> ClientAction.RefreshCapabilities(query, Some cursor)
        | ToolsMsg.Toggle name -> ClientAction.ToggleTool name
        | ToolsMsg.StartEmpty -> ClientAction.StartEmptyDraftTools
