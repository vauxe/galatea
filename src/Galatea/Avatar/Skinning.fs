namespace Galatea.Avatar

open System
open System.Numerics

/// SDEF rotates around an authored center while blending two corrected control points.
/// CPU bounds and GPU deformation share this data contract; runtime deformation stays on the GPU.
module Skinning =
    type internal Palette(rig: RuntimeRig) =
        let inverse =
            match rig.BindLayout with
            | BindLayout.TranslationOnly -> rig.Bones |> Array.map (fun b -> Matrix4x4.CreateTranslation(-b.Position))
            | BindLayout.Affine _ -> Array.empty

        member _.Evaluate(world: Matrix4x4 array, skin: Matrix4x4 array) =
            let head = rig.Head

            match rig.BindLayout with
            | BindLayout.TranslationOnly ->
                for i = 0 to skin.Length - 1 do
                    skin[i] <- inverse[i] * world[i]

                if head >= 0 && head < skin.Length then
                    skin[head]
                else
                    Matrix4x4.Identity
            | BindLayout.Affine bind ->
                BindLayout.fill bind.Palette world skin

                if head >= 0 && head < world.Length then
                    bind.InverseRestWorld[head] * world[head]
                else
                    Matrix4x4.Identity

    // Rows here are columns in WGSL. The cofactor is det(M) * inverse-transpose(M).
    let normal (m: Matrix4x4) (n: Vector3) =
        let x = Vector3(m.M11, m.M12, m.M13)
        let y = Vector3(m.M21, m.M22, m.M23)
        let z = Vector3(m.M31, m.M32, m.M33)
        // The determinant test is relative to scale so tiny units do not
        // turn a well-conditioned nonuniform transform into a singular one.
        let largest = Vector3.Max(Vector3.Abs x, Vector3.Max(Vector3.Abs y, Vector3.Abs z))
        let k = max largest.X (max largest.Y largest.Z)
        let factor = if k > 0.f then 1.f / k else 1.f
        let x, y, z = x * factor, y * factor, z * factor
        let yz = Vector3.Cross(y, z)
        let det = Vector3.Dot(x, yz)

        let transformed =
            if abs det <= 1e-12f then
                n.X * x + n.Y * y + n.Z * z
            else
                (n.X * yz + n.Y * Vector3.Cross(z, x) + n.Z * Vector3.Cross(x, y))
                * MathF.CopySign(1.f, det)

        SpringMath.direction (-Vector3.UnitZ) transformed

    let internal restVertices palette (vertices: Vertex array) =
        if Array.isEmpty palette then
            vertices
        else
            vertices
            |> Array.map (fun v ->
                let m = BindLayout.blend palette v

                { v with
                    Position = Vector3.Transform(v.Position, m)
                    Normal = normal m v.Normal
                })

    let rotation (matrix: Matrix4x4) =
        let x = Vector3(matrix.M11, matrix.M12, matrix.M13)
        let y = Vector3(matrix.M21, matrix.M22, matrix.M23)
        let z = Vector3(matrix.M31, matrix.M32, matrix.M33)

        let invalid value =
            not (Single.IsFinite value) || abs value > 0.002f

        if
            invalid (x.LengthSquared() - 1.f)
            || invalid (y.LengthSquared() - 1.f)
            || invalid (z.LengthSquared() - 1.f)
            || invalid (Vector3.Dot(x, y))
            || invalid (Vector3.Dot(y, z))
            || invalid (Vector3.Dot(z, x))
            || invalid (Vector3.Dot(Vector3.Cross(x, y), z) - 1.f)
            || invalid matrix.M14
            || invalid matrix.M24
            || invalid matrix.M34
            || invalid (matrix.M44 - 1.f)
            || not (
                Single.IsFinite matrix.M41
                && Single.IsFinite matrix.M42
                && Single.IsFinite matrix.M43
            )
        then
            invalidArg "pose" "SDEF requires finite rigid bone transforms without scale or reflection."

        Quaternion.Normalize(Quaternion.CreateFromRotationMatrix matrix)

    let controls (sdef: Sdef) weight =
        let average = sdef.Radius0 * weight + sdef.Radius1 * (1.f - weight)
        sdef.Center + (sdef.Radius0 - average) * 0.5f, sdef.Center + (sdef.Radius1 - average) * 0.5f

    /// Borrows one fixed pose; callers must not mutate its matrices while using this evaluator.
    /// Position-only evaluation skips normals.
    type Evaluator(matrices: Matrix4x4 array) =
        let rotations = Array.zeroCreate<Quaternion> matrices.Length

        let boneRotation bone =
            if rotations[bone].LengthSquared() = 0.f then
                rotations[bone] <- rotation matrices[bone]

            rotations[bone]

        member _.Position(vertex: Vertex, position) =
            match vertex.Sdef with
            | Some sdef ->
                if vertex.Bones.Length <> 2 || vertex.Weights.Length <> 2 then
                    invalidArg "vertex" "SDEF requires two bone influences."

                let a, b = vertex.Bones[0], vertex.Bones[1]
                let w = vertex.Weights[0]
                let c0, c1 = controls sdef w
                let q = Quaternion.Slerp(boneRotation a, boneRotation b, 1.f - w)

                Vector3.Transform(position - sdef.Center, q)
                + Vector3.Transform(c0, matrices[a]) * w
                + Vector3.Transform(c1, matrices[b]) * (1.f - w)
            | None ->
                let mutable p = Vector3.Zero

                for j in 0 .. vertex.Bones.Length - 1 do
                    let matrix = matrices[vertex.Bones[j]]
                    p <- p + Vector3.Transform(position, matrix) * vertex.Weights[j]

                p

        member _.Normal(vertex: Vertex, value: Vector3) =
            match vertex.Sdef with
            | Some _ ->
                let a, b = vertex.Bones[0], vertex.Bones[1]
                Vector3.Transform(value, Quaternion.Slerp(boneRotation a, boneRotation b, 1.f - vertex.Weights[0]))
            | None -> normal (BindLayout.blend matrices vertex) value
