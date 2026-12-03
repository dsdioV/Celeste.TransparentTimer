using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

namespace Celeste.Mod.TransparentTimer;

public class TransparentTimerModule : EverestModule {
    public static TransparentTimerModule Instance { get; private set; }
    public override Type SettingsType => typeof(TransparentTimerSettings);
    public static TransparentTimerSettings Settings => (TransparentTimerSettings)Instance._Settings;

    private static bool _isRenderingTimer;
    private static bool _playerOverlapsTimer;
    private ILHook _mtexDrawHook;

    public TransparentTimerModule() { Instance = this; }

    public override void Load() {
        // Timer's own methods — no guard needed; all Colors belong to the timer.
        IL.Celeste.SpeedrunTimerDisplay.Render += ModColors(ApplyOpacity);
        IL.Celeste.SpeedrunTimerDisplay.DrawTime += ModColors(ApplyOpacity);

        // Chapter-mode: bg.Draw(Vector2) → internally calls get_White().
        // Hook it with a guarded opacity so only timer rendering is affected.
        var mtexDraw1 = typeof(MTexture).GetMethod("Draw", [typeof(Vector2)]);
        if (mtexDraw1 != null)
            _mtexDrawHook = new ILHook(mtexDraw1, ModColors(GuardedOpacity));

        On.Celeste.SpeedrunTimerDisplay.Render += OnRender;
    }

    public override void Unload() {
        IL.Celeste.SpeedrunTimerDisplay.Render -= ModColors(ApplyOpacity);
        IL.Celeste.SpeedrunTimerDisplay.DrawTime -= ModColors(ApplyOpacity);
        _mtexDrawHook?.Dispose();
        On.Celeste.SpeedrunTimerDisplay.Render -= OnRender;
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

    // ── IL hook factory ────────────────────────────────────────────────

    private static ILContext.Manipulator ModColors(Func<Color, Color> opacity) => il => {
        var cursor = new ILCursor(il);
        var positions = new List<int>();
        while (cursor.TryGotoNext(MoveType.After, IsColorProducer))
            positions.Add(cursor.Index);
        for (int i = positions.Count - 1; i >= 0; i--) {
            cursor.Index = positions[i];
            cursor.EmitDelegate(opacity);
        }
    };

    private static bool IsColorProducer(Instruction instr) {
        if ((instr.OpCode == OpCodes.Call || instr.OpCode == OpCodes.Callvirt)
            && instr.Operand is MethodReference m
            && m.DeclaringType.FullName == "Microsoft.Xna.Framework.Color"
            && m.ReturnType.FullName == "Microsoft.Xna.Framework.Color"
            && m.Name != "op_Multiply")
            return true;
        if (instr.OpCode == OpCodes.Newobj
            && instr.Operand is MethodReference ctor
            && ctor.DeclaringType.FullName == "Microsoft.Xna.Framework.Color")
            return true;
        if ((instr.OpCode == OpCodes.Call || instr.OpCode == OpCodes.Callvirt)
            && instr.Operand is MethodReference hex
            && hex.DeclaringType.FullName == "Monocle.Calc"
            && hex.Name == "HexToColor")
            return true;
        if ((instr.OpCode == OpCodes.Ldsfld || instr.OpCode == OpCodes.Ldfld)
            && instr.Operand is FieldReference f
            && f.FieldType.FullName == "Microsoft.Xna.Framework.Color")
            return true;
        if (instr.OpCode == OpCodes.Ldobj
            && instr.Operand is TypeReference t
            && t.FullName == "Microsoft.Xna.Framework.Color")
            return true;
        return false;
    }

    // ── Opacity functions ──────────────────────────────────────────────

    private static Color ApplyOpacity(Color c) {
        if (!ShouldApplyOpacity()) return c;
        return c * (Settings.Opacity / 10f);
    }

    private static Color GuardedOpacity(Color c) {
        if (!_isRenderingTimer || !ShouldApplyOpacity()) return c;
        return c * (Settings.Opacity / 10f);
    }

    private static bool ShouldApplyOpacity() {
        return Settings.Enabled && (!Settings.OnlyWhenOverlapping || _playerOverlapsTimer);
    }

    // ── On hook ────────────────────────────────────────────────────────

    private static void OnRender(On.Celeste.SpeedrunTimerDisplay.orig_Render orig, SpeedrunTimerDisplay self) {
        if (!Settings.Enabled) { orig(self); return; }

        _playerOverlapsTimer = !Settings.OnlyWhenOverlapping || PlayerOverlapsTimer(self);
        _isRenderingTimer = true;
        try {
            orig(self);
        } finally {
            _isRenderingTimer = false;
            _playerOverlapsTimer = false;
        }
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
