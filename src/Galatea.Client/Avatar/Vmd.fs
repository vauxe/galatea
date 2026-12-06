namespace Galatea.Avatar

open System
open System.IO
open System.Numerics
open System.Text
open System.Collections.Generic

/// Bounded MMD Vocaloid Motion Data (.vmd) bone and Morph keyframe loader and 30 FPS Bezier evaluator.
module Vmd =
    [<Struct>]
    [<NoComparison>]
    type BoneKeyframe =
        {
            Frame: int
            Translation: Vector3
            Rotation: Quaternion
            /// Packed (x1, y1, x2, y2) control bytes in [0..127] for X, Y, Z, and Rotation channels (16 bytes -> two uint64s).
            CurveLo: uint64
            CurveHi: uint64
        }

    [<Struct>]
    type MorphKeyframe = { Frame: int; Weight: float32 }

    [<NoComparison>]
    type BoneTrack = { Bone: int; Keys: BoneKeyframe array }

    type MorphTrack =
        {
            Morph: int
            Keys: MorphKeyframe array
        }

    [<NoComparison>]
    type Clip =
        {
            ModelName: string
            MaxFrame: int
            BoneTracks: BoneTrack array
            MorphTracks: MorphTrack array
        }

    let private shiftJis =
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)
        Encoding.GetEncoding 932

    let private finiteVec3 (v: Vector3) =
        Single.IsFinite v.X && Single.IsFinite v.Y && Single.IsFinite v.Z

    let private finiteQuat (q: Quaternion) =
        Single.IsFinite q.X
        && Single.IsFinite q.Y
        && Single.IsFinite q.Z
        && Single.IsFinite q.W

    let private readFixedShiftJis (reader: BinaryReader) count =
        let bytes = reader.ReadBytes count

        if bytes.Length <> count then
            invalidArg "motion" "Unexpected end of VMD file."

        let length =
            match Array.IndexOf(bytes, 0uy) with
            | -1 -> count
            | idx -> idx

        shiftJis.GetString(bytes, 0, length)

    let packCurve (interp: byte array) =
        if interp.Length < 16 then
            invalidArg "motion" "VMD interpolation table requires at least 16 bytes."

        let clampByte (b: byte) = uint64 (min 127uy b)
        // Channel c in 0..3 (X, Y, Z, Rot): x1 = interp[c], y1 = interp[4+c], x2 = interp[8+c], y2 = interp[12+c].
        let packChannel c =
            clampByte interp[c]
            ||| (clampByte interp[4 + c] <<< 8)
            ||| (clampByte interp[8 + c] <<< 16)
            ||| (clampByte interp[12 + c] <<< 24)

        let lo = packChannel 0 ||| (packChannel 1 <<< 32)
        let hi = packChannel 2 ||| (packChannel 3 <<< 32)
        struct (lo, hi)

    let private evalChannelBezier (packed: uint32) (u: float32) =
        if u <= 0.f then
            0.f
        elif u >= 1.f then
            1.f
        else
            let x1 = int (packed &&& 0xFFu)
            let y1 = int ((packed >>> 8) &&& 0xFFu)
            let x2 = int ((packed >>> 16) &&& 0xFFu)
            let y2 = int ((packed >>> 24) &&& 0xFFu)

            if x1 = y1 && x2 = y2 then
                u
            else
                let px1 = float32 x1 / 127.f
                let py1 = float32 y1 / 127.f
                let px2 = float32 x2 / 127.f
                let py2 = float32 y2 / 127.f
                let mutable lo = 0.f
                let mutable hi = 1.f
                let mutable s = u

                for _ in 1..8 do
                    let inv = 1.f - s
                    let bx = 3.f * inv * inv * s * px1 + 3.f * inv * s * s * px2 + s * s * s
                    let err = bx - u

                    if abs err > 1e-5f then
                        if err < 0.f then lo <- s else hi <- s

                        let dbx =
                            3.f * inv * inv * px1 + 6.f * inv * s * (px2 - px1) + 3.f * s * s * (1.f - px2)

                        if dbx > 1e-4f then
                            let next = s - err / dbx

                            s <- if next > lo && next < hi then next else 0.5f * (lo + hi)
                        else
                            s <- 0.5f * (lo + hi)

                let inv = 1.f - s
                Math.Clamp(3.f * inv * inv * s * py1 + 3.f * inv * s * s * py2 + s * s * s, 0.f, 1.f)

    let private upperBoundBone (keys: BoneKeyframe array) (frame: float32) =
        let mutable lo = 0
        let mutable hi = keys.Length - 1

        while lo + 1 < hi do
            let mid = (lo + hi) >>> 1

            if float32 keys[mid].Frame <= frame then
                lo <- mid
            else
                hi <- mid

        lo

    let private upperBoundMorph (keys: MorphKeyframe array) (frame: float32) =
        let mutable lo = 0
        let mutable hi = keys.Length - 1

        while lo + 1 < hi do
            let mid = (lo + hi) >>> 1

            if float32 keys[mid].Frame <= frame then
                lo <- mid
            else
                hi <- mid

        lo

    /// Loads and validates a binary VMD v1 or v2 clip bounded to 64 MiB and 500,000 keys per section.
    let load (model: Model) (path: string) : Clip =
        use stream = File.OpenRead path

        if stream.Length < 34L || stream.Length > 64L * 1024L * 1024L then
            invalidArg "motion" "VMD files must be between 34 bytes and 64 MiB."

        use reader = new BinaryReader(stream, Encoding.ASCII, true)
        let headerBytes = reader.ReadBytes 30

        let headerLen =
            match Array.IndexOf(headerBytes, 0uy) with
            | -1 -> 30
            | idx -> idx

        let magic = Encoding.ASCII.GetString(headerBytes, 0, headerLen)

        let modelNameBytes =
            if magic.StartsWith("Vocaloid Motion Data 0002", StringComparison.Ordinal) then
                20
            elif magic.StartsWith("Vocaloid Motion Data file", StringComparison.Ordinal) then
                10
            else
                invalidArg "motion" "Unsupported or malformed VMD header."

        let authoredModelName = readFixedShiftJis reader modelNameBytes

        if stream.Length - stream.Position < 4L then
            invalidArg "motion" "Truncated VMD header."

        let boneKeyCount = reader.ReadInt32()

        if
            boneKeyCount < 0
            || boneKeyCount > 500000
            || stream.Length - stream.Position < int64 boneKeyCount * 111L
        then
            invalidArg "motion" "Invalid or excessive VMD bone keyframe count."

        let boneByName = Dictionary<string, int>(StringComparer.Ordinal)

        for i in 0 .. model.Bones.Length - 1 do
            let name = model.Bones[i].Name

            if not (String.IsNullOrEmpty name) && not (boneByName.ContainsKey name) then
                boneByName[name] <- i

        let morphByName = Dictionary<string, int>(StringComparer.Ordinal)

        for i in 0 .. model.Morphs.Length - 1 do
            let name = model.Morphs[i].Name

            if not (String.IsNullOrEmpty name) && not (morphByName.ContainsKey name) then
                morphByName[name] <- i

        let boneBuckets = Dictionary<int, ResizeArray<BoneKeyframe>>()
        let mutable maxFrame = 0

        for _ in 1..boneKeyCount do
            let name = readFixedShiftJis reader 15
            let frame = reader.ReadInt32()

            if frame < 0 || frame > 1000000 then
                invalidArg "motion" "VMD bone keyframe index out of bounds."

            let tx = reader.ReadSingle()
            let ty = reader.ReadSingle()
            let tz = reader.ReadSingle()
            let qx = reader.ReadSingle()
            let qy = reader.ReadSingle()
            let qz = reader.ReadSingle()
            let qw = reader.ReadSingle()
            let interp = reader.ReadBytes 64

            if interp.Length <> 64 then
                invalidArg "motion" "Unexpected end of VMD bone keyframe."

            let trans = Vector3(tx, ty, tz)
            let rawQuat = Quaternion(qx, qy, qz, qw)

            if
                not (finiteVec3 trans)
                || not (finiteQuat rawQuat)
                || trans.Length() > model.Height * 50.f
            then
                invalidArg "motion" "Non-finite or out-of-bounds VMD bone transform."

            if frame > maxFrame then
                maxFrame <- frame

            match boneByName.TryGetValue name with
            | true, boneIdx ->
                let qLenSq = rawQuat.LengthSquared()

                let rot =
                    if qLenSq > 1e-10f then
                        Quaternion.Normalize rawQuat
                    else
                        Quaternion.Identity

                let struct (lo, hi) = packCurve interp

                let list =
                    match boneBuckets.TryGetValue boneIdx with
                    | true, existing -> existing
                    | _ ->
                        let created = ResizeArray<BoneKeyframe>()
                        boneBuckets[boneIdx] <- created
                        created

                list.Add
                    {
                        Frame = frame
                        Translation = trans
                        Rotation = rot
                        CurveLo = lo
                        CurveHi = hi
                    }
            | _ -> ()

        let morphBuckets = Dictionary<int, ResizeArray<MorphKeyframe>>()

        if stream.Length - stream.Position >= 4L then
            let morphKeyCount = reader.ReadInt32()

            if
                morphKeyCount < 0
                || morphKeyCount > 500000
                || stream.Length - stream.Position < int64 morphKeyCount * 23L
            then
                invalidArg "motion" "Invalid or excessive VMD morph keyframe count."

            for _ in 1..morphKeyCount do
                let name = readFixedShiftJis reader 15
                let frame = reader.ReadInt32()
                let weight = reader.ReadSingle()

                if frame < 0 || frame > 1000000 || not (Single.IsFinite weight) then
                    invalidArg "motion" "Invalid VMD morph keyframe."

                if frame > maxFrame then
                    maxFrame <- frame

                match morphByName.TryGetValue name with
                | true, morphIdx ->
                    let list =
                        match morphBuckets.TryGetValue morphIdx with
                        | true, existing -> existing
                        | _ ->
                            let created = ResizeArray<MorphKeyframe>()
                            morphBuckets[morphIdx] <- created
                            created

                    list.Add
                        {
                            Frame = frame
                            Weight = Math.Clamp(weight, 0.f, 2.f)
                        }
                | _ -> ()

        let sortDedupBone (items: ResizeArray<BoneKeyframe>) =
            let arr = items.ToArray()
            Array.sortInPlaceBy (fun (k: BoneKeyframe) -> k.Frame) arr
            let dedup = ResizeArray<BoneKeyframe>(arr.Length)

            for k in arr do
                if dedup.Count > 0 && dedup[dedup.Count - 1].Frame = k.Frame then
                    dedup[dedup.Count - 1] <- k
                else
                    dedup.Add k

            dedup.ToArray()

        let sortDedupMorph (items: ResizeArray<MorphKeyframe>) =
            let arr = items.ToArray()
            Array.sortInPlaceBy (fun (k: MorphKeyframe) -> k.Frame) arr
            let dedup = ResizeArray<MorphKeyframe>(arr.Length)

            for k in arr do
                if dedup.Count > 0 && dedup[dedup.Count - 1].Frame = k.Frame then
                    dedup[dedup.Count - 1] <- k
                else
                    dedup.Add k

            dedup.ToArray()

        let boneTracks =
            boneBuckets
            |> Seq.sortBy _.Key
            |> Seq.map (fun kv ->
                {
                    Bone = kv.Key
                    Keys = sortDedupBone kv.Value
                })
            |> Seq.toArray

        let morphTracks =
            morphBuckets
            |> Seq.sortBy _.Key
            |> Seq.map (fun kv ->
                {
                    Morph = kv.Key
                    Keys = sortDedupMorph kv.Value
                })
            |> Seq.toArray

        {
            ModelName = authoredModelName
            MaxFrame = maxFrame
            BoneTracks = boneTracks
            MorphTracks = morphTracks
        }

    /// Evaluates bone translations/rotations and Morph weights at 30 FPS, looping smoothly when MaxFrame > 0.
    let evaluate
        (clip: Clip)
        (timeSeconds: float)
        (rotations: Quaternion array)
        (translations: Vector3 array)
        (weights: float32 array)
        =
        let frame =
            if clip.MaxFrame <= 0 || not (Double.IsFinite timeSeconds) then
                0.f
            else
                let duration = float clip.MaxFrame / 30.0
                let rem = timeSeconds % duration
                let wrapped = if rem < 0.0 then rem + duration else rem
                float32 (wrapped * 30.0)

        for track in clip.BoneTracks do
            let keys = track.Keys

            if keys.Length = 1 || frame <= float32 keys[0].Frame then
                translations[track.Bone] <- keys[0].Translation
                rotations[track.Bone] <- keys[0].Rotation
            elif frame >= float32 keys[keys.Length - 1].Frame then
                let last = keys[keys.Length - 1]
                translations[track.Bone] <- last.Translation
                rotations[track.Bone] <- last.Rotation
            else
                let i = upperBoundBone keys frame
                let k0 = keys[i]
                let k1 = keys[i + 1]
                let span = float32 (max 1 (k1.Frame - k0.Frame))
                let u = Math.Clamp((frame - float32 k0.Frame) / span, 0.f, 1.f)
                let tx = evalChannelBezier (uint32 (k1.CurveLo &&& 0xFFFFFFFFUL)) u
                let ty = evalChannelBezier (uint32 (k1.CurveLo >>> 32)) u
                let tz = evalChannelBezier (uint32 (k1.CurveHi &&& 0xFFFFFFFFUL)) u
                let tr = evalChannelBezier (uint32 (k1.CurveHi >>> 32)) u

                translations[track.Bone] <-
                    Vector3(
                        k0.Translation.X + (k1.Translation.X - k0.Translation.X) * tx,
                        k0.Translation.Y + (k1.Translation.Y - k0.Translation.Y) * ty,
                        k0.Translation.Z + (k1.Translation.Z - k0.Translation.Z) * tz
                    )

                let q1 =
                    if Quaternion.Dot(k0.Rotation, k1.Rotation) < 0.f then
                        Quaternion(-k1.Rotation.X, -k1.Rotation.Y, -k1.Rotation.Z, -k1.Rotation.W)
                    else
                        k1.Rotation

                rotations[track.Bone] <- Quaternion.Normalize(Quaternion.Slerp(k0.Rotation, q1, tr))

        for track in clip.MorphTracks do
            let keys = track.Keys

            let w =
                if keys.Length = 1 || frame <= float32 keys[0].Frame then
                    keys[0].Weight
                elif frame >= float32 keys[keys.Length - 1].Frame then
                    keys[keys.Length - 1].Weight
                else
                    let i = upperBoundMorph keys frame
                    let k0 = keys[i]
                    let k1 = keys[i + 1]
                    let span = float32 (max 1 (k1.Frame - k0.Frame))
                    let u = Math.Clamp((frame - float32 k0.Frame) / span, 0.f, 1.f)
                    k0.Weight + (k1.Weight - k0.Weight) * u

            weights[track.Morph] <- w
