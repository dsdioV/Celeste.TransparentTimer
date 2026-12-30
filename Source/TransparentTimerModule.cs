using Microsoft.Xna.Framework.Graphics;

namespace Celeste.Mod.TransparentTimer;

public class TransparentTimerModule : EverestModule {
    public static TransparentTimerModule Instance { get; private set; }
    public override Type SettingsType => typeof(TransparentTimerSettings);
    public static TransparentTimerSettings Settings => (TransparentTimerSettings)Instance._Settings;

    private static VirtualRenderTarget _timerTarget;
    private static bool _renderingToBuffer;
    private static bool _bufferReady;
    private static bool _hideTimer;
    private static bool _blittedThisFrame;

    public TransparentTimerModule() { Instance = this; }

    public override void Load() {
        On.Celeste.Level.BeforeRender += OnLevelBeforeRender;
        On.Celeste.SpeedrunTimerDisplay.Render += OnRender;
    }

    public override void Unload() {
        On.Celeste.Level.BeforeRender -= OnLevelBeforeRender;
        On.Celeste.SpeedrunTimerDisplay.Render -= OnRender;
        _timerTarget?.Dispose();
        _timerTarget = null;
        _renderingToBuffer = false;
        _bufferReady = false;
        _hideTimer = false;
        _blittedThisFrame = false;
    }

    public override void CreateModMenuSection(TextMenu menu, bool inGame, FMOD.Studio.EventInstance snapshot) {
        menu.Add(new TextMenu.SubHeader(Dialog.Clean("TRANSPARENT_TIMER") + " | v." + Metadata.VersionString));
        menu.Add(new TextMenu.OnOff(Dialog.Clean("TRANSPARENT_TIMER_ENABLED"), Settings.Enabled).Change(v => {
            Settings.Enabled = v; Instance.SaveSettings();
        }));
        menu.Add(new TextMenu.Slider(Dialog.Clean("TRANSPARENT_TIMER_OPACITY"), i => (i * 10) + "%", 0, 10, Settings.Opacity).Change(i => {
            Settings.Opacity = i; Instance.SaveSettings();
        }));
        menu.Add(new TextMenu.OnOff(Dialog.Clean("TRANSPARENT_TIMER_OVERLAP_ONLY"), Settings.OnlyWhenOverlapping).Change(v => {
            Settings.OnlyWhenOverlapping = v; Instance.SaveSettings();
        }));
    }

    private static void OnLevelBeforeRender(On.Celeste.Level.orig_BeforeRender orig, Level self) {
        _bufferReady = false;
        _hideTimer = false;
        _blittedThisFrame = false;

        if (Settings.Enabled
            && Settings.Opacity < 10
            && global::Celeste.Settings.Instance.SpeedrunClock != SpeedrunType.Off) {
            RenderTimersToBuffer(self);
        }

        orig(self);
    }

    private static void RenderTimersToBuffer(Level level) {
        List<Entity> hudEntities = level[Tags.HUD];
        bool anyToBuffer = false;

        for (int i = 0; i < hudEntities.Count; i++) {
            if (hudEntities[i] is SpeedrunTimerDisplay timer
                && timer.Visible
                && timer.DrawLerp > 0f
                && ShouldApplyOpacity(timer)) {
                anyToBuffer = true;
                break;
            }
        }

        if (!anyToBuffer)
            return;

        if (Settings.Opacity <= 0) {
            _hideTimer = true;
            return;
        }

        if (_timerTarget == null || _timerTarget.IsDisposed)
            _timerTarget = VirtualContent.CreateRenderTarget("transparent-timer", 1920, 1080);

        GraphicsDevice gd = Engine.Graphics.GraphicsDevice;
        gd.SetRenderTarget(_timerTarget);
        gd.Clear(Color.Transparent);

        Draw.SpriteBatch.Begin(
            SpriteSortMode.Deferred,
            BlendState.AlphaBlend,
            SamplerState.LinearClamp,
            DepthStencilState.Default,
            RasterizerState.CullNone,
            null,
            Matrix.Identity
        );

        _renderingToBuffer = true;
        try {
            for (int i = 0; i < hudEntities.Count; i++) {
                if (hudEntities[i] is SpeedrunTimerDisplay timer
                    && timer.Visible
                    && timer.DrawLerp > 0f
                    && ShouldApplyOpacity(timer)) {
                    timer.Render();
                }
            }
        } finally {
            _renderingToBuffer = false;
            Draw.SpriteBatch.End();
            gd.SetRenderTarget(null);
            gd.Viewport = Engine.Viewport;
        }

        _bufferReady = true;
    }

    private static void OnRender(On.Celeste.SpeedrunTimerDisplay.orig_Render orig, SpeedrunTimerDisplay self) {
        if (_renderingToBuffer) {
            orig(self);
            return;
        }

        if (Settings.Enabled && Settings.Opacity < 10 && ShouldApplyOpacity(self)) {
            if (_hideTimer)
                return;

            if (_bufferReady) {
                if (!_blittedThisFrame) {
                    _blittedThisFrame = true;
                    Draw.SpriteBatch.Draw((RenderTarget2D)_timerTarget, Vector2.Zero, Color.White * (Settings.Opacity / 10f));
                }
                return;
            }
        }

        orig(self);
    }

    private static bool ShouldApplyOpacity(SpeedrunTimerDisplay timer) {
        return !Settings.OnlyWhenOverlapping || PlayerOverlapsTimer(timer);
    }

    private static bool PlayerOverlapsTimer(SpeedrunTimerDisplay timer) {
        if (timer.Scene is not Level level || timer.DrawLerp <= 0f)
            return false;

        Player player = level.Tracker.GetEntity<Player>();
        if (player == null || player.Collider == null)
            return false;

        float widestTimeWidth;
        float timerHeight;

        if (global::Celeste.Settings.Instance.SpeedrunClock == SpeedrunType.Chapter) {
            string chapterTime = TimeSpan.FromTicks(level.Session.Time).ShortGameplayFormat();
            widestTimeWidth = SpeedrunTimerDisplay.GetTimeWidth(chapterTime);
            timerHeight = SpeedrunTimerDisplay.GuiChapterHeight;
        } else if (global::Celeste.Settings.Instance.SpeedrunClock == SpeedrunType.File) {
            TimeSpan fileTime = TimeSpan.FromTicks(SaveData.Instance.Time);
            int hours = (int)fileTime.TotalHours;
            string fileTimeText = hours + fileTime.ToString("\\:mm\\:ss\\.fff");

            TimeSpan chapterTime = TimeSpan.FromTicks(level.Session.Time);
            string chapterTimeText = chapterTime.TotalHours >= 1.0
                ? (int)chapterTime.TotalHours + ":" + chapterTime.ToString("mm\\:ss")
                : chapterTime.ToString("mm\\:ss");

            widestTimeWidth = Math.Max(
                SpeedrunTimerDisplay.GetTimeWidth(fileTimeText),
                SpeedrunTimerDisplay.GetTimeWidth(chapterTimeText, 0.6f)
            );
            timerHeight = SpeedrunTimerDisplay.GuiFileHeight;
        } else {
            return false;
        }

        float timerX = -300f * Ease.CubeIn(1f - timer.DrawLerp);
        float timerWidth = 32f + widestTimeWidth;

        Rectangle playerBounds = player.Collider.Bounds;
        playerBounds.Inflate(4, 4);

        Vector2 playerTopLeft = Vector2.Transform(new Vector2(playerBounds.Left, playerBounds.Top), level.Camera.Matrix);
        Vector2 playerBottomRight = Vector2.Transform(new Vector2(playerBounds.Right, playerBounds.Bottom), level.Camera.Matrix);
        float hudScaleX = 1920f / level.Camera.Viewport.Width;
        float hudScaleY = 1080f / level.Camera.Viewport.Height;

        float playerLeft = Math.Min(playerTopLeft.X, playerBottomRight.X) * hudScaleX;
        float playerRight = Math.Max(playerTopLeft.X, playerBottomRight.X) * hudScaleX;
        float playerTop = Math.Min(playerTopLeft.Y, playerBottomRight.Y) * hudScaleY;
        float playerBottom = Math.Max(playerTopLeft.Y, playerBottomRight.Y) * hudScaleY;

        return playerRight > timerX
            && playerLeft < timerX + timerWidth
            && playerBottom > timer.Y
            && playerTop < timer.Y + timerHeight;
    }
}
