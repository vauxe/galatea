namespace Galatea.App.Backend

open System
open System.IO
open Galatea.App
open Galatea.Protocol
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

module internal GroupPresets =
    let private target = PresetFiles.target "groups" ".json"
    let private maximumBytes = int ClientLimits.maxMessageUtf8Bytes

    let list data =
        PresetFiles.guard (fun () ->
            PresetFiles.folder "groups" data
            |> Result.map (PresetFiles.names ".json" >> Seq.sort >> Seq.toList))

    let private memberFile: JsonCodec.Codec<GroupPresetMember> =
        JsonCodec.record (fun handle role_prompt profile is_coordinator workspace provider model reasoning_effort ->
            ({
                handle = handle
                role_prompt = role_prompt
                profile = profile
                is_coordinator = is_coordinator
                workspace = workspace
                provider = provider
                model = model
                reasoning_effort = Change.ofOverride reasoning_effort
            }
            : GroupPresetMember))
        |> JsonCodec.req "handle" ProtocolCodecs.handleName (fun (value: GroupPresetMember) -> value.handle)
        |> JsonCodec.opt
            "role_prompt"
            (ProtocolFields.boundedNonblank ClientLimits.maxInstructionsUtf8Bytes)
            _.role_prompt
        |> JsonCodec.opt "profile" ProtocolFields.profileName _.profile
        |> JsonCodec.req "is_coordinator" JsonCodec.bool _.is_coordinator
        |> JsonCodec.req "workspace" ProtocolCodecs.groupWorkspace _.workspace
        |> JsonCodec.opt "provider" ProtocolFields.identity _.provider
        |> JsonCodec.opt "model" ProtocolFields.identity _.model
        |> JsonCodec.opt
            "reasoning_effort"
            (JsonCodec.option ProtocolFields.identity)
            (_.reasoning_effort >> Change.toOverride)
        |> JsonCodec.objectCodec

    let private presetFile: JsonCodec.Codec<GroupPreset> =
        JsonCodec.record (fun name title members ->
            {
                name = name
                title = title
                members = members
            })
        |> JsonCodec.req "name" ProtocolFields.profileName (fun (value: GroupPreset) -> value.name)
        |> JsonCodec.req "title" ProtocolFields.identity _.title
        |> JsonCodec.req "members" (JsonCodec.list memberFile) _.members
        |> JsonCodec.objectCodec

    let private read data (name: ProfileName) =
        PresetFiles.guard (fun () ->
            result {
                let! _, path = target data name
                let bytes = BoundedIO.readDirectFile maximumBytes "Group preset" path

                let! preset =
                    JsonCodec.decodeText presetFile (Utf8.decode bytes) |> Result.mapError string

                do! check (preset.name = name.value) "Group preset name must match its filename."
                return preset
            })

    let get data name =
        read data name |> Result.bind GroupPreset.validate

    let expand data name workdir =
        read data name
        |> Result.bind (fun preset ->
            let members = List.map (GroupPreset.memberSpec workdir) preset.members

            GroupRequest.Create(preset.title, members)
            |> GroupRequest.validate
            |> Result.map (fun _ -> preset.title, members))

    let save data (preset: GroupPreset) =
        PresetFiles.guard (fun () ->
            result {
                let! name = ProfileName.tryCreate preset.name
                let! folder, path = target data name
                let text = JsonCodec.encodeToString presetFile preset
                do! check (Utf8.byteCount text <= maximumBytes) "Group preset exceeds the file size limit."
                do! PresetFiles.write folder path text
                return preset
            })

    let delete data (name: ProfileName) =
        PresetFiles.guard (fun () ->
            result {
                let! _, path = target data name
                do! check (File.Exists path) "Group preset is unavailable."
                File.Delete path
                return name.value
            })

    let private fromGroup
        (readModel: Galatea.Agent.Settings -> Result<Galatea.App.Providers.ProviderConfiguration option, string>)
        (host: Galatea.Agent.Host)
        (store: Galatea.Agent.Store)
        name
        id
        =
        result {
            let! group =
                host.GetGroup(Galatea.Agent.GroupId id) |> ofOption "Group is unavailable."

            let memberSpec (member_: Galatea.Agent.GroupMemberRecord) : Result<GroupPresetMember, string> =
                result {
                    let! session =
                        store.Session member_.sessionId |> ofOption "Member Session is unavailable."

                    let settings = session.settings

                    do!
                        check
                            (not (Galatea.Agent.Workspace.isBlindReview settings.workspace))
                            "Borrowed read-only worktree members cannot be saved in a Group preset."

                    let! binding = readModel settings

                    return
                        {
                            handle = member_.handle
                            role_prompt = settings.instructions |> Option.filter (String.IsNullOrWhiteSpace >> not)
                            profile = settings.profile
                            provider = binding |> Option.map _.provider
                            model =
                                if String.IsNullOrWhiteSpace settings.model then
                                    None
                                else
                                    Some settings.model
                            reasoning_effort = Change.replace settings.effort
                            is_coordinator = member_.isCoordinator
                            workspace = BackendProjection.groupWorkspace settings.workspace
                        }
                }

            let! specs = traverse memberSpec group.members

            return
                {
                    name = name
                    title = group.title
                    members = specs
                }
        }

    let request readModel data host store =
        function
        | GroupPresetRequest.SaveGroup(name, id) ->
            fromGroup readModel host store name.value id
            |> Result.bind GroupPreset.validate
            |> Result.bind (save data)
            |> Result.map GroupPresetReply.Saved
        | GroupPresetRequest.List -> list data |> Result.map GroupPresetReply.Listed
        | GroupPresetRequest.Get name -> get data name |> Result.map GroupPresetReply.Found
        | GroupPresetRequest.Save preset -> save data preset |> Result.map GroupPresetReply.Saved
        | GroupPresetRequest.Delete name -> delete data name |> Result.map GroupPresetReply.Deleted
