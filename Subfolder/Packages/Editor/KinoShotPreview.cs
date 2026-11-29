// This file is part of Prowl.Kino, the virtual camera library for the Prowl Game Engine.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.Graphite.Rendering;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Vector.Spatial;

using SColor = System.Drawing.Color;

namespace Prowl.Kino.Editor;

/// <summary>
/// The scene view's preview of the selected shot, in the bottom-right corner where a selected Camera shows
/// what it sees: the same size, the same resize grip, the same Align With View and minimize buttons, with
/// the shot's composition guides drawn over it.
/// </summary>
/// <remarks>
/// <para>
/// A Kino Camera has no Camera of its own, so one hidden camera stands in for the brain's. It is posed at
/// the shot, takes the shot's lens and the brain camera's look (background, effects, anti aliasing), and
/// draws the real scene - lighting, geometry and the follow target are exactly what the game will show,
/// without entering play mode or making the shot live. It is hidden, never saved, and left out of the
/// game's own camera list.
/// </para>
/// <para>
/// One instance per scene view, kept in that view's tool state: each has its own target at its own size
/// and its own render view, so one view's effect history never bleeds into another's.
/// </para>
/// </remarks>
public sealed class KinoShotPreview
{
    private const float Margin = 12f, MinWidth = 120f, MaxFraction = 0.8f, Corner = 22f, Button = 22f;

    // Shared by every scene view for the session, as the camera preview's are.
    private static float s_width = 280f;
    private static bool s_minimized;

    // The stand-in camera every view renders the shot through, posed again before each render.
    private static GameObject? s_rig;
    private static Camera? s_camera;

    // Every preview holding a target or a view, so all of them can be let go at once.
    private static readonly HashSet<KinoShotPreview> s_holding = [];

    private RenderView? _view;
    private RenderTexture? _target;
    private KinoCamera? _lastSource;
    private float _widthAtDragStart;
    private bool _reported;

    /// <summary>Whether the scene view shows this shot. Not when its object has a real Camera: the scene view previews that one itself.</summary>
    public static bool Shows(KinoCamera? vcam)
        => vcam.IsValid() && vcam!.GameObject.IsValid() && vcam.GameObject.Scene.IsValid()
           && vcam.GameObject.GetComponent<Camera>().IsNotValid();

    /// <summary>
    /// The aspect a shot is composed and previewed at: the one the brain's camera last rendered at, which is
    /// what the game shows, or 16:9 with no brain to ask.
    /// </summary>
    public static float ShotAspect()
    {
        KinoBrain? brain = KinoCore.MainBrain;
        Camera? output = brain.IsValid() ? brain!.OutputCamera : null;
        float aspect = output.IsValid() ? output!.Aspect : 0f;
        return float.IsFinite(aspect) && aspect > 0.01f ? aspect : 16f / 9f;
    }

    /// <summary>Renders the shot and draws it in the bottom-right of a scene view.</summary>
    /// <param name="viewport">The scene view's size, which the preview places and sizes itself within.</param>
    /// <param name="view">The scene view's camera, which Align With View copies.</param>
    public void Draw(Paper paper, string id, KinoCamera vcam, Float2 viewport, Camera? view)
    {
        var font = EditorTheme.DefaultFont;
        if (font == null)
            return;

        float viewWidth = viewport.X, viewHeight = viewport.Y;

        if (s_minimized)
        {
            _lastSource = null;
            IconButton(paper, font, $"{id}_show", EditorIcons.Camera, Loc.Get("scene.camera_preview_show"),
                    () => s_minimized = false)
                .PositionType(PositionType.SelfDirected)
                .Position(viewWidth - Button - 6 - Margin, viewHeight - Button - 6 - Margin)
                .Size(Button + 6, Button + 6)
                .BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1);
            return;
        }

        float aspect = ShotAspect();
        (float w, float h) = Size(aspect, viewWidth, viewHeight);
        // Too small to show: forget the source too, so the next image starts its history over.
        if (w <= 0f)
        {
            _lastSource = null;
            return;
        }

        if (!Render(vcam, (int)w, (int)h, aspect, out KinoState state))
            return;

        RenderTexture? target = _target;
        if (target.IsNotValid() || target!.MainTexture.IsNotValid())
            return;

        // The size this frame's image was rendered at, so a resize drag never stretches it for a frame.
        w = target.Width;
        h = target.Height;
        float round = Origami.Current.Metrics.ContainerRounding;

        KinoComposition? guides = KinoEditorUtil.TryGetComposition(vcam, out KinoComposition found) ? found : null;
        Float2? subject = guides.HasValue ? ResolveSubject(vcam, state, w / h) : null;

        using (paper.Box(id)
            .PositionType(PositionType.SelfDirected)
            .Position(viewWidth - w - Margin, viewHeight - h - Margin)
            .Size(w, h)
            // Interactable, so a click on the preview does not pick through it into the scene.
            .StopEventPropagation()
            .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
            {
                float rx = (float)r.Min.X, ry = (float)r.Min.Y, rw = (float)r.Size.X, rh = (float)r.Size.Y;

                // Flipped vertically: the render target has Y=0 at the bottom, the canvas at the top.
                canvas.SetBrushTexture(target.MainTexture);
                canvas.SetBrushTextureTransform(Transform2D.CreateTranslation(rx, ry + rh) * Transform2D.CreateScale(rw, -rh));
                canvas.RoundedRectFilled(rx, ry, rw, rh, round, round, round, round, SColor.White);
                canvas.ClearBrushTexture();

                if (guides.HasValue)
                    KinoCompositionGuide.Draw(canvas, r, guides.Value, subject);

                canvas.RoundedRect(rx + 0.5f, ry + 0.5f, rw - 1f, rh - 1f, round, round, round, round);
                canvas.SetStrokeColor(vcam.IsValid() && vcam.IsLive ? EditorTheme.Green400 : EditorTheme.BorderSoft);
                canvas.SetStrokeWidth(1f);
                canvas.Stroke();
            }))
            .Enter())
        {
            // Top-left grip: dragging up and left grows the preview, which stays anchored bottom-right.
            paper.Box($"{id}_grip")
                .PositionType(PositionType.SelfDirected).Position(4, 4).Size(Corner, Corner)
                .BackgroundColor(EditorTheme.Glass)
                .Rounded(round)
                .Hovered.BackgroundColor(EditorTheme.Hover).End()
                .Cursor(PaperCursor.ResizeNWSE)
                .Tooltip(Loc.Get("scene.camera_preview_resize"))
                .OnDragStart(_ => _widthAtDragStart = w)
                .OnDragging(e =>
                {
                    float dragAspect = w / h;
                    float dx = (float)e.TotalDelta.X, dy = (float)e.TotalDelta.Y * dragAspect;
                    // Whichever axis moved further leads, so a diagonal drag tracks the cursor.
                    float maxW = MathF.Min(viewWidth, viewHeight * dragAspect) * MaxFraction;
                    s_width = Math.Clamp(_widthAtDragStart - (MathF.Abs(dx) > MathF.Abs(dy) ? dx : dy), MinWidth, MathF.Max(MinWidth, maxW));
                })
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                {
                    // Three diagonal grip lines tucked into the corner, shortest at the very corner.
                    float x = (float)r.Min.X + 5, y = (float)r.Min.Y + 5;
                    canvas.SetStrokeColor(EditorTheme.Ink400);
                    canvas.SetStrokeWidth(1.25f);
                    for (int i = 1; i <= 3; i++)
                    {
                        float len = i * 4f;
                        canvas.BeginPath();
                        canvas.MoveTo(x, y + len);
                        canvas.LineTo(x + len, y);
                        canvas.Stroke();
                    }
                }));

            // A body component places the camera itself, so moving the object to the view would be
            // undone on the next frame: Align With View is only offered when the object is the shot.
            bool canAlign = view.IsValid() && KinoEditorUtil.StageWinner(vcam, KinoStage.Body).IsNotValid();
            int buttons = canAlign ? 2 : 1;

            // Top-right: put the shot where the scene view is looking, then hide the preview.
            using (paper.Row($"{id}_btns")
                .PositionType(PositionType.SelfDirected).Position(w - buttons * Button - 4 - 2 * (buttons - 1), 4)
                .Size(buttons * Button + 2 * (buttons - 1), Button).Gap(2)
                .Enter())
            {
                if (canAlign)
                    IconButton(paper, font, $"{id}_align", EditorIcons.ArrowsToEye, Loc.Get("hierarchy.align_with_view"),
                        () =>
                        {
                            AlignWithView(vcam, view!);
                            _lastSource = null; // a jump: start the effect history over
                        });

                IconButton(paper, font, $"{id}_hide", EditorIcons.Minimize, Loc.Get("scene.camera_preview_hide"),
                    () => s_minimized = true);
            }
        }
    }

    /// <summary>Lets go of every preview's target and view, and the stand-in camera. They are made again when next drawn.</summary>
    public static void ReleaseAll()
    {
        foreach (KinoShotPreview preview in s_holding)
            preview.ReleaseOwn();
        s_holding.Clear();

        if (s_rig.IsValid())
            s_rig!.Destroy();
        s_rig = null;
        s_camera = null;
    }

    /// <summary>Points the stand-in camera at the shot and renders the scene through it into this view's target.</summary>
    private bool Render(KinoCamera vcam, int width, int height, float aspect, out KinoState state)
    {
        state = default;
        Scene world = vcam.GameObject.Scene;

        try
        {
            RenderWorld? renderWorld = world.Rendering.World;
            if (Graphics.Renderer == null || renderWorld == null)
                return false;

            Camera camera = EnsureRig(world);
            EnsureTarget(width, height);
            s_holding.Add(this);

            // Evaluated here rather than read: with no brain in the scene nothing else would ever run this
            // camera's pipeline, and the preview would be showing a shot that was never worked out.
            state = vcam.Evaluate(aspect);
            camera.Transform.SetPositionAndRotation(state.FinalPosition, state.FinalRotation);
            state.Lens.ApplyTo(camera);
            MirrorLook(camera, world);

            // The preview's own view: its effect history stays apart from every other render.
            _view ??= Graphics.Renderer.CreateView(renderWorld, "Kino Shot Preview");
            // Another shot, or a gap: don't blend the old history into this one.
            if (!ReferenceEquals(vcam, _lastSource))
                _view.Cut();
            _lastSource = vcam;

            // Preview, not RenderTexture: screen-space canvases would lay out again at the preview's pixel
            // size, every frame alongside the Game view's. World-space UI still draws.
            camera.Render(new CameraRenderOptions { FallbackTarget = _target, View = _view, Kind = ViewKind.Preview });
            _reported = false;
            return true;
        }
        catch (Exception ex)
        {
            // A preview is never worth taking the scene view down for, nor a log line every frame.
            if (!_reported)
                Debug.LogException($"[Kino] The shot preview of '{vcam.GameObject.Name}' could not be rendered", ex);
            _reported = true;
            _lastSource = null;
            return false;
        }
    }

    /// <summary>The stand-in camera, made in <paramref name="world"/> the first time and again whenever it went away with its world.</summary>
    private static Camera EnsureRig(Scene world)
    {
        if (s_rig.IsValid() && s_camera.IsValid() && ReferenceEquals(s_rig!.Scene, world))
            return s_camera!;

        if (s_rig.IsValid())
            s_rig!.Destroy();

        // Hidden before the camera joins, so the game's camera list and main camera never see it.
        GameObject rig = world.Create("Kino Shot Preview");
        rig.HideFlags = HideFlags.HideAndDontSave | HideFlags.NoGizmos;
        s_rig = rig;
        s_camera = rig.AddComponent<Camera>();
        return s_camera;
    }

    /// <summary>
    /// Borrows the look of the camera the shot will be seen through - the brain's, else the scene's main
    /// camera - so effects, exposure and background match the game. A new camera's defaults stand in without one.
    /// </summary>
    private static void MirrorLook(Camera rig, Scene world)
    {
        KinoBrain? brain = KinoCore.MainBrain;
        Camera? look = brain.IsValid() ? brain!.OutputCamera : null;
        if (look.IsNotValid())
            look = world.MainCamera;
        if (look.IsNotValid() || ReferenceEquals(look, rig))
            return;

        rig.PostProcessing = look!.PostProcessing;
        rig.Profile = look.Profile;
        rig.VolumeMask = look.VolumeMask;
        rig.VolumeTrigger = look.VolumeTrigger;
        rig.EV100 = look.EV100;
        rig.BackgroundColor = look.BackgroundColor;
        rig.CullingMask = look.CullingMask;
        rig.OverrideRendering = look.OverrideRendering;
        rig.HDR = look.HDR;
        rig.RenderingPath = look.RenderingPath;
        rig.EarlyDepth = look.EarlyDepth;
        rig.AntiAliasing = look.AntiAliasing;
        rig.Fxaa = look.Fxaa;
        rig.Smaa = look.Smaa;
        rig.Taa = look.Taa;
        rig.OverrideTransparencySort = look.OverrideTransparencySort;
        rig.TransparencySortMode = look.TransparencySortMode;
        rig.TransparencySortAxis = look.TransparencySortAxis;

        // A camera that draws over what is there would leave the preview's last frame showing through.
        // Only set on a change: setting it has every world look for its main camera again.
        CameraBackground background = look.Background == CameraBackground.None ? CameraBackground.Skybox : look.Background;
        if (rig.Background != background)
            rig.Background = background;
    }

    /// <summary>Moves the shot's object to the scene view's pose, as one undo step.</summary>
    private static void AlignWithView(KinoCamera vcam, Camera view)
    {
        if (vcam.IsNotValid() || vcam.GameObject.IsNotValid())
            return;

        Undo.RecordObject(vcam.GameObject, "Align With View");
        vcam.GameObject.Transform.SetPositionAndRotation(view.Transform.Position, view.Transform.Rotation);
        vcam.Snap();
    }

    /// <summary>Where the subject lands on screen in this shot, or null when it is not in view.</summary>
    private static Float2? ResolveSubject(KinoCamera vcam, in KinoState state, float aspect)
    {
        Float3 point;
        if (vcam.HasLookAt) point = vcam.LookAtPosition;
        else if (vcam.HasFollow) point = vcam.FollowPosition;
        else return null;

        return KinoScreen.TargetToNdc(state.FinalPosition, state.FinalRotation, point, state.Lens, aspect,
            out Float2 ndc, out _)
            ? ndc
            : null;
    }

    /// <summary>
    /// The preview's size: the user's width at the shot's aspect, kept inside the viewport. Zero when the
    /// viewport is too small to hold even the smallest preview.
    /// </summary>
    private static (float W, float H) Size(float aspect, float viewWidth, float viewHeight)
    {
        float maxW = MathF.Min(viewWidth * MaxFraction, viewHeight * MaxFraction * aspect);
        if (maxW < MinWidth)
            return (0f, 0f);

        // Clamped here, not stored: each scene view has its own limit, and the width the user chose stays as it was.
        float w = Math.Clamp(s_width, MinWidth, maxW);
        return (w, w / aspect);
    }

    private void EnsureTarget(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (_target.IsValid() && _target!.Width == width && _target.Height == height)
            return;

        if (_target.IsValid())
            _target!.Dispose();
        _target = new RenderTexture(width, height, true, [TextureFormat.RGBA8]);
    }

    private void ReleaseOwn()
    {
        if (_target.IsValid())
            _target!.Dispose();
        _target = null;
        _view?.Dispose();
        _view = null;
        _lastSource = null;
    }

    private static ElementBuilder IconButton(Paper paper, Scribe.FontFile font, string id, string glyph, string tooltip, Action onClick)
        => paper.Box(id).Size(Button, Button).Rounded(EditorTheme.Roundness)
            .BackgroundColor(EditorTheme.Glass)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Text(glyph, font).TextColor(EditorTheme.Ink500).FontSize(11f).Alignment(TextAlignment.MiddleCenter)
            .Cursor(PaperCursor.Pointer)
            .Tooltip(tooltip)
            .IsNotFocusable()
            .OnClick(_ => onClick());
}
