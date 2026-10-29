# Avatar visual quality plan

Status: active research and material iteration; terminal-only scope retained on 2026-10-29.

The current implementation includes same-frame captures, indexed material profiles, and receiver-plane shadow filtering.
SDEF deformation now retains the model's authored controls.
Explicit motion profiles now supply bounded bone springs and capsule collision controls for secondary animation.
Experimental graphical windows and their commands, configuration, integration, tests, and documentation have been removed.
Shared rendering improvements and offline pixel captures remain available for diagnostics.
The current material iteration adds procedural HDR softbox reflections and optional multi-direction soft shadows.
Pigment overrides now separate uniform paint color from baked texture lighting while preserving transparency.
The latest user selection combines animation-style faces with soft material lighting.
Painted finishes and controlled clear-coat reflections remain useful material references.
The local reference viewport is 960 by 640 pixels, targeting a 30 FPS frame interval.
Local captures use the WSL D3D12 OpenGL adapter on a discrete GPU.
The user selected Windows Terminal for terminal acceptance; local captures also record its actual font and cell dimensions.
An independent Animasa Luka model now supplies a second local compatibility baseline with explicitly assigned material roles.
Use [implementation status](status.md#terminal-rendering-and-performance) for remaining qualification limits.

The selected target combines an animation-style face with softly lit hair, clothing, and painted surfaces.
Premium Hatsune Miku collectibles remain references for material separation and lighting.
The terminal is the only product presentation surface; an independent graphical window is not a deliverable.
Current terminal presentation uses colored characters; pixel captures provide diagnostic evidence before character fitting.
Any future pixel presentation must remain inside the terminal and requires a supported terminal integration.
Facial readability, soft shadows, painted eyes, and controlled reflections take priority over globally applied hard cel-shading.

Improve character appearance through authored assets, specialized shading, stable motion, and appropriate presentation.
The first milestone is one reference character with clear facial features and consistent lighting during movement.
Comparisons use selected reference images and clips; feature counts do not establish visual quality.

This plan owns sequencing and acceptance decisions.
[Terminal avatar](avatar.md) owns operational contracts.
[Implementation status](status.md#terminal-rendering-and-performance) owns implementation gaps and qualification boundaries.
Writing this plan does not change those contracts or establish visual acceptance.

## Scope and target

Combine artist-controlled facial diffuse shading with physically based studio materials.
Non-photorealistic rendering, abbreviated NPR, remains available where the reference requires painted shadow or highlight shapes.
Physical lighting supplies soft illumination, material responses, and environmental integration.

Keep rendering within App.Avatar and its renderer process.
Preserve the [module boundaries](../ARCHITECTURE.md#responsibilities-and-dependencies), optional-avatar failure behavior, and conversation responsiveness.
Continue using the current wgpu bridge for the first milestone.

Evaluate the product output and its diagnostic source separately:

| Output | Quality target | Acceptance boundary |
|---|---|---|
| Diagnostic pixel image | Reference-informed character appearance and stable movement before character fitting. | Supports diagnosis; cannot establish terminal visual acceptance. |
| Terminal characters | Recognizable expressions, coherent colors, stable silhouettes, and readable conversation. | Primary delivery; requires screenshots and interaction checks in Windows Terminal. |

Character fitting restricts each cell to one glyph and two colors.
An improved source image can still lose eyelashes, small highlights, and mouth details during fitting.
A diagnostic image export establishes source quality; it does not deliver a new display mode.

## Starting implementation

The inspected working tree already provides these mechanisms:

- Toon and Sphere textures, studio lighting, shadow mapping, and material profiles.
- Physical specular shading, anisotropy, roughness maps, and clear coat.
- HDR color targets, 4× MSAA, weighted transparency, and highlight compression.
- Screen-space contours and temporal selection of terminal characters.
- An isolated renderer process and bounded frame ownership.

[Scene shading](../src/Galatea.App/Avatar/Assets/shaders/scene.wgsl) and [image resolve](../src/Galatea.App/Avatar/Assets/shaders/resolve.wgsl) implement the appearance stages.
The [native bridge](../src/Galatea.App/Avatar/Native/wgpu-renderer.c) owns their GPU resources and pass execution.
The existing local lighting adjustment favors facial readability; retain it in the initial comparison baseline.

Use the [status page](status.md#terminal-rendering-and-performance) for PMX compatibility, animation, and presentation limitations.
Recheck these files before implementation because independent work can change the baseline.

## Delivery sequence

| Phase | Deliverable | Depends on | Relative uncertainty |
|---|---|---|---|
| P0 | Reproducible image, motion, and timing baseline. | Available reference assets. | Low engineering; reference selection remains open. |
| P1 | Versioned material and asset contracts. | P0 visual targets. | Medium; asset preparation affects scope. |
| P2 | One complete face, eye, and hair treatment. | P1 and authored control textures. | High; requires technical art iteration. |
| P3 | Stable shadows, outlines, transparency, and sampling. | P2 appearance. | Medium to high. |
| P4 | Correct deformation and coherent secondary animation. | P1 asset audit and P2 appearance. | High; depends on the model. |
| P5 | Terminal presentation, removal of experimental windows, and qualification. | P2 through P4. | Actual terminal appearance and interaction. |

Make P0 the first implementation change.
Keep subsequent changes small enough for paired visual review and independent rollback.
Plan calendar dates after P0 identifies the assets, target hardware, and presentation scope.

### P0 Establish visual and performance evidence

Select one licensed reference character and three target images showing the desired appearance.
Include front, three-quarter, and side views.
Add a second compatible model before qualification to detect accidental overfitting.
Keep private model assets and captures under ignored `artifacts/avatar-quality/` directories.

Add an opt-in diagnostic capture path before glyph fitting.
Capture the resolved RGB image, reconstructed glyph image, and actual terminal screenshot for identical scene inputs.
Preserve the production rendering equations and pass order in the diagnostic path.
Account for capture buffers before allocation under the applicable resource budgets.
Keep diagnostic readback and file writes outside ordinary frame production.

Record model, texture, and profile hashes with camera, lighting, pose time, renderer revision, and local source changes.
Record GPU, driver, backend, terminal, font, viewport, and sampling settings.
Use fixed scene time and recorded inputs for reproducible comparisons.

Use these initial review cases:

| Case | Inputs | Inspect |
|---|---|---|
| Portrait | Front and both three-quarter views; frontal, side, and rear lighting. | Eyes, nose, mouth, skin color, and hair separation. |
| Full body | Front and side views with neutral and raised arms. | Silhouette, joints, clothing, and intersections. |
| Motion | Ten-second slow turn, blink, expression change, and wave. | Shadow transitions, highlights, outlines, and deformation. |
| Presentation | 80×24 and 120×36 avatar grids where layout permits. | Facial readability and glyph stability. |
| Interaction | Typing, streaming, resize, hide, pause, and shutdown. | Input response, stale frames, and cleanup. |

Measure GPU passes, submission, readback, pipe transfer, and terminal output separately where instrumentation permits.
Separate startup and warm frames; exclude pauses from active-render timing.
Record median, P95, maximum, sample count, and memory measurements with their accounting domains.
Run timing comparisons with diagnostic capture disabled.

Proposed initial target: 30 rendered frames per second at the selected reference viewport.
This implies a 33.3 ms frame interval; rendering duration and terminal presentation require separate measurements.
Freeze an achievable frame budget and an input-latency regression threshold before P2.
If the baseline misses the target, identify the limiting stage before increasing visual workload.

Acceptance: reproduce the cases and classify each visible defect as asset, shading, animation, or presentation related.
Use the paired images to select terminal framing, material contrast, and character-detail priorities.
Record the decision, target device, numeric budgets, and reference set in the implementation proposal.

### P1 Define explicit material and asset contracts

Extend [material profiles](../src/Galatea.App/Avatar/MaterialProfile.fs) with a versioned schema.
Represent material roles explicitly: generic, face, eye, hair, cloth, and metal.
Use a model fingerprint and material indices to disambiguate repeated material names.
Keep names as readable validation metadata.

Define each control texture's channels, color space, UV set, filtering, and required dimensions.
Treat masks and signed distance fields as linear data.
A signed distance field, abbreviated SDF, encodes distance from an authored boundary for threshold-based shadow control.
Specify head orientation, shading normals, outline normals, and hair direction data where a selected technique requires them.

Preserve existing profiles through an explicit legacy reader.
For the new schema, reject unknown fields, duplicate keys, unsupported versions, and invalid values.
An omitted advanced profile selects the existing generic path.
An explicitly selected profile with missing required assets fails avatar loading with a useful notice.
Validate assets and cumulative budgets before GPU upload.

Audit the reference model's normals, UVs, alpha edges, material assignments, weights, and expressions.
Repair assets in derived copies with source provenance.
Provide a minimal profile example and an authoring checklist.

Acceptance: valid legacy assets retain their behavior, and invalid advanced profiles fail predictably.
Both reference models must resolve material roles without name-based heuristics.

### P2 Complete the reference character appearance

Implement specialized shading within the existing scene pipeline.
Share common lighting calculations while keeping each material's behavior explicit.

| Material | Work | Acceptance |
|---|---|---|
| Face | Tune soft studio shading first. Add authored shadow control only for a demonstrated reference requirement. | Both turn directions preserve the intended nose and cheek shapes. |
| Eyes | Control iris color, highlights, and eyelid occlusion independently. | Eyes remain legible through blinks, side lighting, and close views. |
| Hair | Use authored directions and masks to shape highlight bands. | Highlights follow the intended locks without isolated sparkling pixels. |
| Skin | Control shadow hue and specular response separately. | Skin matches the reference without broad clipped highlights. |
| Clothing and metal | Reuse physical material responses with explicit stylization controls. | Adjacent materials remain distinguishable under the same lighting. |

If SDF shading is selected, define behavior for frontal, rear, and nearly vertical lights.
Define how any facial shadow control combines with hair shadows and external occluders.
Keep head-space lighting stable when the character rotates independently of the camera.
Make eye visibility through hair an explicit material rule if the reference requires it.

Acceptance: paired images and motion clips match the selected reference's principal shapes and colors.
Review facial readability in terminal output independently.
Record remaining artistic differences before adding post-processing.

### P3 Stabilize motion and edge treatment

Tune character shadow coverage against animated bounds and the full review sequence.
Avoid camera-dependent shadow changes and clipping of raised limbs.
Keep face shape shading and physical occlusion independently inspectable.

Add explicit outline width and color controls where the reference needs them.
Compare the existing contours with expanded geometry or a hybrid technique using the same camera sequence.
Select the simplest technique that passes silhouette and internal-line review.
Keep outline displacement separate from shading normals when required.

Test overlapping eyes, hair, eyelashes, and translucent clothing.
Validate layered contact shadows against an independent visibility reference before accepting receiver-bias or filtering changes.
Unobstructed curved fixtures and increased sample counts do not establish contact-shadow quality.
Check reference convergence, visibility agreement, frame cost, and actual terminal output before selecting a sampling mode.
Retain weighted transparency where it meets the reference.
Use a targeted ordering or masking rule where its approximation visibly fails.
Keep color, shadow, and picking visibility rules consistent with their documented purposes.

Start sampling work with the existing MSAA, mipmaps, and highlight filtering.
If temporal reconstruction is justified, include motion vectors for skinning, Morphs, and outlines.
Handle disocclusion and history invalidation before evaluating temporal quality.

Acceptance: the fixed motion sequence has no visible outline popping, shadow clipping, transparency inversion, or persistent trails.
Compare at normal playback speed and inspect suspect frames individually.
Repeated identical inputs must preserve stable output on the qualified configuration.

### P4 Improve deformation and animation

Use the asset audit to select importer changes required by the reference models.
Implement exact SDEF when its approximation causes visible deformation differences.
Add required Morph categories with bounded evaluation and explicit unsupported-feature behavior.
Include group-cycle and invalid-reference checks if group Morphs enter scope.

Blend gaze, blinks, expressions, and gestures through explicit ownership rules.
Prevent simultaneous actions from applying conflicting transforms to the same bones.
Add bounded hair and clothing simulation with fixed simulation steps and controlled catch-up.
Define pause, resume, reset, collision, and non-finite-state behavior.
Preserve deterministic inputs for regression clips.

Acceptance: reference poses preserve joints and facial shapes; motion avoids persistent intersections and unstable oscillation.
Hiding or pausing the avatar must not cause an uncontrolled simulation jump on resume.
Any expansion to full MMD animation compatibility requires its own scope and acceptance cases.

### P5 Deliver and qualify the selected presentation

For terminal delivery, tune framing, contrast, contour strength, and feature scale against actual screenshots.
Test font agreement before changing the fitting algorithm.
Change the glyph atlas only when comparisons identify a missing representable shape.
Report terminal detail limits alongside pixel-image results.

Remove the experimental graphical-window delivery path and its public configuration and command surface.
Keep diagnostic pixel capture separate from the terminal client.
Preserve conversation layout, renderer isolation, input ownership, resize behavior, and bounded shutdown.
Do not substitute a graphical window when terminal character fitting loses source-image detail.

Finish exposure, highlight compression, and color grading against the accepted material appearance.
Add restrained Bloom only when the target reference requires it.
Evaluate environment lighting and reflections when they resolve a recorded visual difference.
Ray tracing requires a demonstrated lighting need, backend support, and an updated performance budget.

Acceptance: terminal presentation passes visual, timing, interaction, and lifecycle review on each declared terminal configuration.
The normal client must not open an independent avatar window.
Pixel captures alone cannot qualify terminal display.

## Code and documentation ownership

| Area | Primary locations |
|---|---|
| Assets and material contracts | `Model.fs`, `TextureImage.fs`, `MaterialProfile.fs` |
| Animation and scene inputs | `Animator.fs`, `SceneState.fs`, `StageRenderer.fs` |
| GPU data and passes | `GpuRaster.fs`, `Native/wgpu-renderer.c`, `Assets/shaders/` |
| Worker lifetime and transport | `WorkerProcess.fs`, `WorkerProtocol.fs`, `FrameCoordinator.fs` |
| Terminal presentation | `Tui/AvatarView.fs`, `Avatar/TerminalFrame.fs`, `Avatar/CellFrame.fs` |
| Automated checks | `tests/Galatea.App.Tests/AvatarTests.fs`, `AvatarWorkerTests.fs`, `tests/Avatar/` |

The first four source rows are relative to `src/Galatea.App/Avatar/`.
The presentation row is relative to `src/Galatea.App/`.
Update [Terminal avatar](avatar.md) when an operational contract changes.
Update [Implementation status](status.md) when a documented gap changes or new qualification evidence becomes available.
Update client contracts and acceptance procedures when a presentation boundary changes.

## Validation and release criteria

Follow the [repository verification requirements](../AGENTS.md#build-test-and-run) for each implementation change.
Managed changes require affected tests and `check` before handoff.
Native or shader changes also require `avatar-native` and the hardware renderer checks.
Ownership changes require the native lifetime check.
Presentation changes require [client acceptance](client-acceptance.md), including actual terminal review.

Test new contracts with synthetic fixtures and validate appearance with the reference assets.
Use image tolerances for cross-driver comparisons; exact pixel equality is not a portable acceptance rule.
Keep visual judgments, numerical image differences, and performance results distinct.
Preserve the existing resource limits unless measured requirements justify a documented change.

Each phase delivers its implementation, relevant tests, profile or asset recipe, paired captures, and a short acceptance report.
Record rejected alternatives only when they explain the selected tradeoff.
Remove experiments that do not improve the accepted output.

## Technical references

### Public rendering project review

Reviewed on 2026-10-29 against the current wgpu scene, resolve, and character-fitting passes.
These projects supply different references; their screenshots do not establish quality with Galatea's assets or terminal output.
The review covers public documentation and selected source, without running the external engines.

| Project and inspected evidence | Useful mechanism | Application to Galatea |
|---|---|---|
| [Ray-MMD](https://github.com/ray-cast/ray-mmd), [material shading](https://github.com/ray-cast/ray-mmd/blob/master/Shader/ShadingMaterials.fxsub), and [IBL](https://github.com/ray-cast/ray-mmd/blob/master/Shader/ibl.fxsub) | Separates diffuse, specular, environment response, and occlusion. | Retain soft physical materials. Review local reflection occlusion when a matched reference demonstrates excessive reflected light. |
| [Unity Toon Shader](https://github.com/Unity-Technologies/com.unity.toonshader), [color and control maps](https://github.com/Unity-Technologies/com.unity.toonshader/blob/master/com.unity.toonshader/Documentation~/Basic.md) | Explicit light and shade colors, with authored position maps. | Separate face art direction from physical material response. Add authored masks only after scalar controls show their limits. |
| [lilToon](https://github.com/lilxyzw/lilToon), [transition filtering](https://github.com/lilxyzw/lilToon/blob/master/Assets/lilToon/Shader/Includes/lil_common_functions.hlsl) | Uses screen derivatives to filter Toon boundaries. | Filter narrow transitions before glyph fitting; compare motion as well as still images. |
| [MToon 1.0 specification](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_materials_mtoon-1.0/README.md#lighting-model) | Explicit shade color, boundary shift, and feather width. | Use a small per-material diffuse control. The local schema and smooth transition are not an MToon implementation. |
| [JTRP](https://github.com/JasonMa0012/JTRP) | Combines HDRP rendering with specialized outlines and authoring workflows. | Use as a later outline reference; engine migration is outside this iteration. |
| [NiloToon public example](https://github.com/ColinLeung-NiloCat/UnityURPToonLitShaderExample) | A readable URP Toon tutorial. | Use for explanation and comparison. Its public example excludes the full renderer shown in the product screenshots. |

Ray-MMD and lilToon publish MIT licenses; Unity Toon Shader identifies a Unity Companion License for its source.
External model and sample-asset terms require separate review before redistribution.
This iteration adds independently written shader logic; it imports no external engine code or sample assets.

The first implementation adds optional [diffuse bands](avatar.md#material-profiles) to explicitly selected materials.
Tint, boundary shift, transition width, and blend weight control facial shape shading.
Physical cast shadows still attenuate direct light; the band does not erase hair occlusion.
Retain physical hair and clothing responses while comparing both normal turns and animated expressions.

Prioritize subsequent work by observed output loss:

1. Compare face and eye readability at 80×24 and 120×36 cells.
2. If face shading still follows unwanted mesh contours, author control masks and define head-space orientation.
3. If hair highlights fragment, inspect authored normals and UV directions before adding highlight-band textures.
4. If reflected light leaks through contacts, evaluate local occlusion with an independent visibility reference.
5. Add outlines or post-processing only when final character captures demonstrate a benefit.

Keep Bloom, depth of field, and global hard bands outside the initial comparison.
They can consume facial contrast at terminal resolution; their value remains a hypothesis until measured.

[NVIDIA's PCSS integration paper](https://developer.download.nvidia.com/assets/gamedev/docs/PCSS_Integration.pdf) describes blocker search, penumbra estimation, and filtering.
Its receiver-bias discussion informs diagnostics; it does not qualify this renderer's layered character geometry.

[Position Based Dynamics](https://matthias-research.github.io/pages/publications/posBasedDyn.pdf) explains position projection for bounded animation constraints.
The local bone solver uses constrained tip integration; it does not implement the paper's complete cloth system.

[Prime 1 Studio's Miku by neco](https://www.prime1studio.com/piapro-hatsune-miku-art-by-neco/PWPCL-07.html) supplies a collectible appearance reference.
[Good Smile's Miku V4X](https://www.goodsmile.com/en/product/4046/Hatsune%20Miku%20V4X) supplies a complementary reference closer to the classic costume.
Use their product galleries for material and lighting review; different sculpts cannot establish pixel-level rendering equivalence.

[Unity Toon Shader](https://github.com/Unity-Technologies/com.unity.toonshader) documents artist-controlled shade colors, highlights, rim lighting, and outlines.
Use these mechanisms as design references; implementation must respect source licenses.

[Kuro's Unreal Fest 2025 presentation](https://www.bilibili.com/video/av115394463405341/) describes integrating ray-traced reflections, global illumination, and shadows into anime rendering.
Those techniques inform later lighting work; they do not establish requirements for a portrait renderer.

[Ray-MMD](https://github.com/ray-cast/ray-mmd) provides historical MMD material and effect context.
The quality target remains the selected reference artwork and motion, rather than compatibility with its effect pipeline.
