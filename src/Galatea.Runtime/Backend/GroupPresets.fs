namespace Galatea.App.Backend

open System
open System.IO
open System.Text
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

    let private workspace =
        [
            GroupWorkspace.None
            GroupWorkspace.DirRo
            GroupWorkspace.DirRw
            GroupWorkspace.Worktree
        ]
        |> List.map (fun value -> value, value.key)
        |> JsonCodec.enumeration

    let private memberFile: JsonCodec.Codec<GroupPresetMember> =
        JsonCodec.record (fun handle role_prompt profile is_coordinator workspace provider model reasoning_effort ->
            {
                handle = handle
                role_prompt = role_prompt
                profile = profile
                is_coordinator = is_coordinator
                workspace = workspace
                provider = provider
                model = model
                reasoning_effort = Change.ofOverride reasoning_effort
            })
        |> JsonCodec.req "handle" JsonCodec.string (fun (value: GroupPresetMember) -> value.handle)
        |> JsonCodec.opt "role_prompt" JsonCodec.string _.role_prompt
        |> JsonCodec.opt "profile" JsonCodec.string _.profile
        |> JsonCodec.req "is_coordinator" JsonCodec.bool _.is_coordinator
        |> JsonCodec.req "workspace" workspace _.workspace
        |> JsonCodec.opt "provider" JsonCodec.string _.provider
        |> JsonCodec.opt "model" JsonCodec.string _.model
        |> JsonCodec.opt
            "reasoning_effort"
            (JsonCodec.option JsonCodec.string)
            (_.reasoning_effort >> Change.toOverride)
        |> JsonCodec.objectCodec

    let private presetFile: JsonCodec.Codec<GroupPreset> =
        JsonCodec.record (fun name title members ->
            {
                name = name
                title = title
                members = members
            })
        |> JsonCodec.req "name" JsonCodec.string (fun (value: GroupPreset) -> value.name)
        |> JsonCodec.req "title" JsonCodec.string _.title
        |> JsonCodec.req "members" (JsonCodec.list memberFile) _.members
        |> JsonCodec.objectCodec

    let private parse (text: string) =
        JsonCodec.decodeText presetFile text
        |> Result.mapError string
        |> Result.bind GroupPreset.validate

    let get data name =
        PresetFiles.guard (fun () ->
            result {
                let! _, path = target data name
                let bytes = BoundedIO.readDirectFile maximumBytes "Group preset" path
                let! preset = parse (UTF8Encoding(false, true).GetString bytes)
                do! check (preset.name = name) "Group preset name must match its filename."
                return preset
            })

    let save data preset =
        PresetFiles.guard (fun () ->
            result {
                let! preset = GroupPreset.validate preset
                let! folder, path = target data preset.name
                let text = JsonCodec.encodeToString presetFile preset
                do! check (Encoding.UTF8.GetByteCount text <= maximumBytes) "Group preset exceeds the file size limit."
                do! PresetFiles.write folder path text
                return preset
            })

    let delete data name =
        PresetFiles.guard (fun () ->
            result {
                let! _, path = target data name
                do! check (File.Exists path) "Group preset is unavailable."
                File.Delete path
                return name
            })

    let private fromGroup (host: Galatea.Agent.Host) (store: Galatea.Agent.Store) name id =
        result {
            let! group =
                host.GetGroup(Galatea.Agent.GroupId id) |> ofOption "Group is unavailable."

            let memberSpec (member_: Galatea.Agent.GroupMemberRecord) =
                result {
                    let! session =
                        store.Session member_.sessionId |> ofOption "Member Session is unavailable."

                    let settings = session.settings

                    do!
                        check
                            (not (Galatea.Agent.Workspace.isBlindReview settings.workspace))
                            "Borrowed read-only worktree members cannot be saved in a Group preset."

                    let! binding = Config.sessionModel settings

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

    let request data host store =
        function
        | GroupPresetRequest.SaveGroup(name, id) ->
            fromGroup host store name id
            |> Result.bind (save data)
            |> Result.map GroupPresetReply.Saved
        | GroupPresetRequest.List -> list data |> Result.map GroupPresetReply.Listed
        | GroupPresetRequest.Get name -> get data name |> Result.map GroupPresetReply.Found
        | GroupPresetRequest.Save preset -> save data preset |> Result.map GroupPresetReply.Saved
        | GroupPresetRequest.Delete name -> delete data name |> Result.map GroupPresetReply.Deleted
