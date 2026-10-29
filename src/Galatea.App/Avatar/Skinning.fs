namespace Galatea.Avatar

open System
open System.Numerics

/// SDEF rotates around an authored center while blending two corrected control points.
/// CPU bounds and GPU deformation share this data contract; runtime deformation stays on the GPU.
module Skinning =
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

        let transform (vertex: Vertex) position normals =
            match vertex.Sdef with
            | Some sdef ->
                if vertex.Bones.Length <> 2 || vertex.Weights.Length <> 2 then
                    invalidArg "vertex" "SDEF requires two bone influences."

                let a, b = vertex.Bones[0], vertex.Bones[1]
                let w = vertex.Weights[0]
                let c0, c1 = controls sdef w
                let q = Quaternion.Slerp(boneRotation a, boneRotation b, 1.f - w)

                let p =
                    Vector3.Transform(position - sdef.Center, q)
                    + Vector3.Transform(c0, matrices[a]) * w
                    + Vector3.Transform(c1, matrices[b]) * (1.f - w)

                struct (p,
                        if normals then
                            Vector3.Transform(vertex.Normal, q)
                        else
                            Vector3.Zero)
            | None ->
                let mutable p, n = Vector3.Zero, Vector3.Zero

                for j in 0 .. vertex.Bones.Length - 1 do
                    let matrix = matrices[vertex.Bones[j]]
                    p <- p + Vector3.Transform(position, matrix) * vertex.Weights[j]

                    if normals then
                        n <- n + Vector3.TransformNormal(vertex.Normal, matrix) * vertex.Weights[j]

                struct (p, n)

        member _.Position(vertex, position) =
            let struct (p, _) = transform vertex position false
            p

        member _.Transform(vertex, position) =
            let struct (p, n) = transform vertex position true
            p, n
