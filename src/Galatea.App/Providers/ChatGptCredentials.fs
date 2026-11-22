namespace Galatea.App.Providers

open System
open System.IO
open System.Security.AccessControl
open System.Security.Principal
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.App.Common
open ChatGptOAuth

/// One protected registration per file. A stable sidecar locks the complete read/exchange/write transaction.
module internal ChatGptCredentials =
    open ResultWorkflow

    let private fail message = raise (ProviderErrors.local message)

    let private ensure condition message =
        if not condition then
            fail message

    let defaultAuthPath () =
        Path.Combine(AgentDirectory.defaultPath (), "chatgpt", "default.json")

    let private mode = UnixFileMode.UserRead ||| UnixFileMode.UserWrite

    let private plainFile (path: string) =
        ensure
            (File.GetAttributes path &&& FileAttributes.ReparsePoint = enum 0)
            "ChatGPT credential paths must not be symbolic links."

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

        ensure
            (not (isNull descriptor.DiscretionaryAcl)
             && trusted (security.GetOwner typeof<SecurityIdentifier> |> nonNull)
             && not exposed)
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

            ensure
                (File.GetUnixFileMode parent
                 &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite) = enum 0)
                "Store ChatGPT credentials in a directory writable only by its owner."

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

        let otherAccess =
            UnixFileMode.GroupRead
            ||| UnixFileMode.GroupWrite
            ||| UnixFileMode.GroupExecute
            ||| UnixFileMode.OtherRead
            ||| UnixFileMode.OtherWrite
            ||| UnixFileMode.OtherExecute

        if OperatingSystem.IsWindows() then
            checkWindows (FileInfo(path).GetAccessControl()) FileSystemRights.FullControl
        else
            ensure
                (File.GetUnixFileMode path &&& otherAccess = enum 0)
                "ChatGPT credential file must be private (chmod 600)."

        ensure (FileInfo(path).Length <= int64 limit) "ChatGPT credential file exceeds its size limit."
        File.ReadAllText path

    let private parse raw =
        result {
            let! root = objectOf raw
            let! issuerField = optional "issuer" root

            do!
                check
                    (issuerField = Some issuer && not (fst (root.TryGetProperty "auth_mode")))
                    "This is not a Galatea ChatGPT registration. Run galatea auth login with a new file; Codex auth.json is not supported."

            let! client = required "client_id" root
            do! check (client <> dynamicClient) "ChatGPT registration has no issued client ID."
            let! subject = required "subject" root
            let! email = optional "email" root
            let! access = optional "access_token" root

            let! credentials =
                access
                |> traverseOption (fun access ->
                    result {
                        let! refresh = optional "refresh_token" root
                        let! id = required "id_token" root
                        let! expires = int64Field "expires_at" root

                        do!
                            check
                                (expires >= DateTimeOffset.MinValue.ToUnixTimeSeconds()
                                 && expires <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                                "Invalid ChatGPT credential expiry."

                        let! scopes = arrayField "scopes" root |> Result.bind (strings "scopes")

                        return
                            { accessToken = access
                              refreshToken = refresh
                              idToken = id
                              expiresAt = DateTimeOffset.FromUnixTimeSeconds expires
                              scopes = scopes }
                    })

            return
                { clientId = client
                  subject = subject
                  email = email
                  tokens = credentials }
        }

    let tryRead path =
        try
            if File.Exists path then
                readText path |> parse |> Result.map Some |> Result.mapError localError
            else
                Ok None
        with ProviderErrors.Failure(error, code) ->
            Error(error, code)

    let read path = tryRead path |> orRaise

    let writeText path value =
        directory path

        if File.Exists path then
            plainFile path

        let temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp"

        try
            do
                use output = openFile temporary FileMode.CreateNew FileShare.None
                output.Write(Utf8.encode value)
                output.Flush true

            File.Move(temporary, path, true)
        finally
            File.Delete temporary

    let write path (registration: Registration) =
        let tokens = registration.tokens

        let value =
            {| issuer = issuer
               client_id = registration.clientId
               subject = registration.subject
               email = Option.toObj registration.email
               access_token = tokens |> Option.map _.accessToken |> Option.toObj
               refresh_token = tokens |> Option.bind _.refreshToken |> Option.toObj
               id_token = tokens |> Option.map _.idToken |> Option.toObj
               expires_at =
                tokens
                |> Option.map (fun t -> t.expiresAt.ToUnixTimeSeconds())
                |> Option.defaultValue 0L
               scopes = tokens |> Option.map _.scopes |> Option.defaultValue [] |}

        writeText path (JsonSerializer.Serialize value)

    let tryAcquire path (cancellation: CancellationToken) =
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

                return Ok acquired.Value
            with :? OperationCanceledException when not cancellation.IsCancellationRequested ->
                return Error(localError "ChatGPT authentication is busy. Retry after login or refresh completes.")
        }

    let acquire path cancellation =
        task {
            let! outcome = tryAcquire path cancellation
            return orRaise outcome
        }

    let hostId cancellation =
        task {
            let path = Path.Combine(AgentDirectory.defaultPath (), "chatgpt", "host-id")
            use! _held = acquire path cancellation

            if File.Exists path then
                let value = readText path

                ensure
                    (value.StartsWith("urn:uuid:", StringComparison.Ordinal)
                     && fst (Guid.TryParse(value.Substring 9)))
                    "Invalid ChatGPT host identifier."

                return value
            else
                let value = "urn:uuid:" + Guid.NewGuid().ToString()
                writeText path value
                return value
        }
