namespace Galatea.App

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open ChatGptOAuth

/// One protected registration per file. A stable sidecar locks the complete read/exchange/write transaction.
module internal ChatGptCredentials =
    let defaultAuthPath () =
        Path.Combine(AgentDirectory.defaultPath (), "chatgpt", "default.json")

    let private mode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    let private plainFile (path: string) =
        if File.GetAttributes path &&& FileAttributes.ReparsePoint <> enum 0 then
            fail "ChatGPT credential paths must not be symbolic links."

    let private protectWindows (security: FileSystemSecurity) inheritance =
        use identity = WindowsIdentity.GetCurrent()
        let owner = identity.User |> nonNull
        security.SetOwner owner
        security.SetAccessRuleProtection(true, false)

        security.AddAccessRule(
            FileSystemAccessRule(
                owner,
                FileSystemRights.FullControl,
                inheritance,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        )

    let private checkWindows (security: FileSystemSecurity) forbidden =
        use identity = WindowsIdentity.GetCurrent()
        let owner = identity.User |> nonNull

        let trusted (sid: IdentityReference) =
            sid = owner
            || sid = SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)
            || sid = SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)

        let descriptor =
            RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0)

        let exposed =
            security.GetAccessRules(true, true, typeof<SecurityIdentifier>)
            |> Seq.cast<FileSystemAccessRule>
            |> Seq.exists (fun rule ->
                rule.AccessControlType = AccessControlType.Allow
                && rule.PropagationFlags &&& PropagationFlags.InheritOnly = enum 0
                && rule.FileSystemRights &&& forbidden <> enum 0
                && not (trusted rule.IdentityReference))

        if
            isNull descriptor.DiscretionaryAcl
            || not (trusted (security.GetOwner typeof<SecurityIdentifier> |> nonNull))
            || exposed
        then
            fail
                "ChatGPT credential permissions allow another user access. Use a private authentication directory and file."

    let private directory (path: string) =
        let parent = Path.GetDirectoryName(Path.GetFullPath path) |> nonNull

        if OperatingSystem.IsWindows() then
            let security = DirectorySecurity()
            protectWindows security (InheritanceFlags.ContainerInherit ||| InheritanceFlags.ObjectInherit)
            security.CreateDirectory parent |> ignore

            checkWindows
                (DirectoryInfo(parent).GetAccessControl())
                (FileSystemRights.Write
                 ||| FileSystemRights.Delete
                 ||| FileSystemRights.DeleteSubdirectoriesAndFiles
                 ||| FileSystemRights.ChangePermissions
                 ||| FileSystemRights.TakeOwnership)
        else
            Directory.CreateDirectory(parent, mode ||| UnixFileMode.UserExecute) |> ignore

            if
                File.GetUnixFileMode parent
                &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite)
                <> enum 0
            then
                fail "Store ChatGPT credentials in a directory writable only by its owner."

    let private openFile path fileMode share =
        if OperatingSystem.IsWindows() then
            let security = FileSecurity()
            protectWindows security InheritanceFlags.None

            let stream =
                FileInfo(path)
                    .Create(
                        fileMode,
                        FileSystemRights.Read ||| FileSystemRights.Write,
                        share,
                        4096,
                        FileOptions.None,
                        security
                    )

            try
                checkWindows (stream.GetAccessControl()) FileSystemRights.FullControl
                stream
            with _ ->
                stream.Dispose()
                reraise ()
        else
            new FileStream(
                path,
                FileStreamOptions(
                    Mode = fileMode,
                    Access = FileAccess.ReadWrite,
                    Share = share,
                    UnixCreateMode = Nullable mode
                )
            )

    let readText path =
        plainFile path

        if OperatingSystem.IsWindows() then
            checkWindows (FileInfo(path).GetAccessControl()) FileSystemRights.FullControl
        elif
            File.GetUnixFileMode path
            &&& (UnixFileMode.GroupRead
                 ||| UnixFileMode.GroupWrite
                 ||| UnixFileMode.GroupExecute
                 ||| UnixFileMode.OtherRead
                 ||| UnixFileMode.OtherWrite
                 ||| UnixFileMode.OtherExecute)
            <> enum 0
        then
            fail "ChatGPT credential file must be private (chmod 600)."

        if FileInfo(path).Length > int64 limit then
            fail "ChatGPT credential file exceeds its size limit."

        File.ReadAllText path

    let read path =
        if not (File.Exists path) then
            None
        else
            let root = readText path |> objectOf

            if
                optional "issuer" root <> Some issuer
                || (root.TryGetProperty "auth_mode" |> fst)
            then
                fail
                    "This is not a Galatea ChatGPT registration. Run galatea auth login with a new file; Codex auth.json is not supported."

            let client = required "client_id" root

            if client = dynamicClient then
                fail "ChatGPT registration has no issued client ID."

            let credentials =
                match optional "access_token" root with
                | None -> None
                | Some access ->
                    Some
                        { accessToken = access
                          refreshToken = optional "refresh_token" root
                          idToken = required "id_token" root
                          expiresAt = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("expires_at").GetInt64())
                          scopes =
                            root.GetProperty("scopes").EnumerateArray()
                            |> Seq.map (fun item -> item.GetString() |> nonNull)
                            |> Seq.toList }

            Some
                { clientId = client
                  subject = required "subject" root
                  email = optional "email" root
                  tokens = credentials }

    let writeText path value =
        directory path

        if File.Exists path then
            plainFile path

        let temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp"

        try
            do
                use output = openFile temporary FileMode.CreateNew FileShare.None
                let bytes = Utf8.encode value
                output.Write bytes
                output.Flush true

            File.Move(temporary, path, true)
        finally
            if File.Exists temporary then
                File.Delete temporary

    let write path (registration: Registration) =
        let value =
            {| issuer = issuer
               client_id = registration.clientId
               subject = registration.subject
               email = registration.email |> Option.toObj
               access_token = registration.tokens |> Option.map _.accessToken |> Option.toObj
               refresh_token = registration.tokens |> Option.bind _.refreshToken |> Option.toObj
               id_token = registration.tokens |> Option.map _.idToken |> Option.toObj
               expires_at =
                registration.tokens
                |> Option.map (fun token -> token.expiresAt.ToUnixTimeSeconds())
                |> Option.defaultValue 0L
               scopes = registration.tokens |> Option.map _.scopes |> Option.defaultValue [] |}

        writeText path (JsonSerializer.Serialize value)

    let acquire path (cancellation: CancellationToken) =
        task {
            directory path
            let lockPath = path + ".lock"
            use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
            deadline.CancelAfter(TimeSpan.FromSeconds 30.0)
            let mutable acquired = None

            try
                while acquired.IsNone do
                    deadline.Token.ThrowIfCancellationRequested()

                    if File.Exists lockPath then
                        plainFile lockPath

                    try
                        acquired <- Some(openFile lockPath FileMode.OpenOrCreate FileShare.None)
                    with :? IOException ->
                        do! Task.Delay(50, deadline.Token)

                return acquired.Value
            with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return fail "ChatGPT authentication is busy. Retry after login or refresh completes."
        }

    let hostId cancellation =
        task {
            let path = Path.Combine(AgentDirectory.defaultPath (), "chatgpt", "host-id")
            use! _held = acquire path cancellation

            if File.Exists path then
                let value = readText path

                if
                    not (value.StartsWith("urn:uuid:", StringComparison.Ordinal))
                    || not (Guid.TryParse(value.Substring 9) |> fst)
                then
                    fail "Invalid ChatGPT host identifier."

                return value
            else
                let value = "urn:uuid:" + Guid.NewGuid().ToString()
                writeText path value
                return value
        }
