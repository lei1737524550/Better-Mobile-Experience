using System;
using System.ComponentModel;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Terraria;
using BunnyLoader.Interop;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace cain_mobile;

public class MobileConfig : ModConfig
{
    public override ConfigScope Mode => ConfigScope.ClientSide;

    [DefaultValue(true)]
    public bool MinecartProtection = true;

    [DefaultValue(true)]
    public bool BetterQuickBuff = true;

    [DefaultValue(true)]
    public bool BetterZoom = true;

    [DefaultValue(false)]
    public bool AttackDeadZoneProbe = false;

    [DefaultValue(false)]
    public bool MagicMissileContinuousCasting = false;

    [DefaultValue(false)]
    public bool AnglerQuestReset = false;

    public override void OnChanged()
    {
        cain_mobile.ReportConfig(this);
    }
}

public class cain_mobile : Mod
{
    private const float MinZoom = 0.5f;
    private const float MaxZoom = 2.5f;

    private static MobileConfig Config => ModContent.GetInstance<MobileConfig>();
    internal static bool MinecartEnabled => Config?.MinecartProtection ?? false;
    internal static bool QuickBuffEnabled => Config?.BetterQuickBuff ?? false;
    internal static bool ZoomEnabled => Config?.BetterZoom ?? false;
    private static cain_mobile loadedMod;
    internal static bool DeadZoneProbeEnabled => Config?.AttackDeadZoneProbe ?? false;
    internal static bool ContinuousCastingEnabled => Config?.MagicMissileContinuousCasting ?? false;
    internal static bool AnglerResetEnabled => Config?.AnglerQuestReset ?? false;
    internal static void FeatureLog(string message) => loadedMod?.Logger.Info(message);
    private readonly List<(EventInfo Event, Delegate Handler)> newHooks = new();
    internal static bool CastingHookReady { get; private set; }
    internal static int WorldGeneration { get; private set; }

    private int lastZoomState = -1;

    internal static void ReportConfig(MobileConfig config)
    {
        if (config == null)
        {
            loadedMod?.Logger.Info("[BME-Config] active config missing; features disabled");
            return;
        }
        loadedMod?.Logger.Info("[BME-Config] minecart=" + config.MinecartProtection +
            " buff=" + config.BetterQuickBuff + " zoom=" + config.BetterZoom +
            " deadzoneProbe=" + config.AttackDeadZoneProbe +
            " continuousCasting=" + config.MagicMissileContinuousCasting +
            " anglerReset=" + config.AnglerQuestReset);
    }

    [ThreadStatic]
    internal static bool QuickBuffActive;

    public override void Load()
    {
        loadedMod = this;
        ReportConfig(Config);
        var startup = Stopwatch.StartNew();
        TimeInstall("Minecart", () =>
        {
            InstallMinecartHook("TileInteractionsUse", true);
            InstallMinecartHook("TryInteractingWithMinecartTrackInNearbyArea", false);
        });
        TimeInstall("QuickBuff", InstallQuickBuff);
        TimeInstall("Zoom", InstallZoom);
        TimeInstall("CameraMemory", InstallCameraMemory);
        TimeInstall("Casting", InstallCastingHooks);
        TimeInstall("DeadZone", InstallDeadZoneFix);
        // Discard the compatibility lookup cache once installation is finished.
        fallbackHookTypes = null;
        Logger.Info("[BME-Startup] total mod Load=" + startup.ElapsedMilliseconds + " ms");
        Logger.Info("[BetterMobileExperience] Loaded.");
    }


    // Resolve generated hook types by full name. Avoid materializing thousands
    // of proxy types from BunnyLoader.dll on every feature installation.
    private Dictionary<string, Type> fallbackHookTypes;
    private bool fallbackScanAttempted;
    private const BindingFlags HookFlags = BindingFlags.Public | BindingFlags.Static;

    private void TimeInstall(string name, Action install)
    {
        var timer = Stopwatch.StartNew();
        try { install(); }
        finally { Logger.Info("[BME-Startup] " + name + "=" + timer.ElapsedMilliseconds + " ms"); }
    }

    private Type FindHookType(string name, string gameNamespace = null)
    {
        var assembly = typeof(On_Player).Assembly;
        string hookNamespace = typeof(On_Player).Namespace;
        var timer = Stopwatch.StartNew();
        Type found = null;
        // Global mobile types and Terraria types use the generator's namespaces.
        string[] names = { name,
            string.IsNullOrEmpty(hookNamespace) ? name : hookNamespace + "." + name,
            string.IsNullOrEmpty(gameNamespace) ? name : gameNamespace + "." + name };
        foreach (string fullName in names.Distinct())
        {
            found = assembly.GetType(fullName, false, false);
            if (found != null) break;
        }
        if (found == null)
        {
            // Compatibility fallback, at most once, only if exact lookup fails.
            if (!fallbackScanAttempted)
            {
                fallbackScanAttempted = true;
                fallbackHookTypes = new Dictionary<string, Type>(StringComparer.Ordinal);
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                foreach (Type type in types)
                    if (type != null && type.Name.StartsWith("On_", StringComparison.Ordinal) &&
                        !fallbackHookTypes.ContainsKey(type.Name)) fallbackHookTypes.Add(type.Name, type);
                Logger.Info("[BME-Startup] compatibility type scan used");
            }
            if (fallbackHookTypes != null) fallbackHookTypes.TryGetValue(name, out found);
        }
        Logger.Info("[BME-Startup] resolve " + name + "=" + timer.ElapsedMilliseconds + " ms; " +
            (found == null ? "missing" : found.FullName));
        return found;
    }

    // BL names a non-overloaded method exactly; overloads carry a suffix.
    // Keep the old overload enumeration only when the direct event is absent.
    private static IEnumerable<EventInfo> FindHookEvents(Type hookType, string method)
    {
        var exact = hookType.GetEvent(method, HookFlags);
        if (exact != null) return new[] { exact };
        return hookType.GetEvents(HookFlags).Where(e => e.Name.StartsWith(method + "_", StringComparison.Ordinal));
    }

    // New hooks are scoped to the original call. Do not persist item changes.
    public override void Unload()
    {
        foreach (var pair in newHooks)
        {
            try { pair.Event.RemoveEventHandler(null, pair.Handler); }
            catch (Exception ex) { Logger.Info("[BME] unhook: " + ex.Message); }
        }
        newHooks.Clear();
        CastingHookReady = false;
        loadedMod = null;
    }

    internal static bool SupportedMissile(int type) => type == 113 || type == 218 || type == 495;
    private static bool MatchesMissile(int item, int projectile) =>
        (item == 113 && projectile == 16) || (item == 218 && projectile == 34) ||
        (item == 495 && projectile == 79);

    public sealed class CastingScope
    {
        internal Item Item;
        internal bool Channel;
        internal bool AutoReuse;
    }

    public CastingScope BeginCasting(Player player)
    {
        if (!ContinuousCastingEnabled || Main.gameMenu || player.whoAmI != Main.myPlayer || player.dead)
            return null;
        Item item = player.HeldItem;
        if (item == null || !SupportedMissile(item.type)) return null;
        var scope = new CastingScope { Item = item, Channel = item.channel, AutoReuse = item.autoReuse };
        try { item.channel = false; item.autoReuse = true; }
        catch { EndCasting(scope); throw; }
        return scope;
    }

    public void EndCasting(CastingScope scope)
    {
        if (scope == null) return;
        scope.Item.channel = scope.Channel;
        scope.Item.autoReuse = scope.AutoReuse;
    }

    public sealed class ProjectileScope
    {
        internal Player Owner;
        internal bool Channel;
    }

    public ProjectileScope BeginMissileAI(Projectile projectile)
    {
        if (!ContinuousCastingEnabled || !CastingHookReady || Main.gameMenu || projectile.owner != Main.myPlayer)
            return null;
        if (projectile.type != 16 && projectile.type != 34 && projectile.type != 79) return null;
        Player owner = Main.player[projectile.owner];
        if (owner == null || !owner.active || owner.dead) return null;
        Item held = owner.HeldItem;
        if (held == null || !MatchesMissile(held.type, projectile.type) || !owner.channel) return null;
        var scope = new ProjectileScope { Owner = owner, Channel = owner.channel };
        owner.channel = false;
        return scope;
    }

    public void EndMissileAI(ProjectileScope scope)
    {
        if (scope != null) scope.Owner.channel = scope.Channel;
    }

    private int InstallScopedHook(Type hookType, string method, Type selfType, Type scopeType,
        string beginName, string endName)
    {
        if (hookType == null) return 0;
        int installed = 0;
        foreach (var evt in FindHookEvents(hookType, method))
        {
            if (evt.Name != method && evt.Name != method + "_int" && evt.Name != method + "_Int32") continue;
            try
            {
                Type handler = evt.EventHandlerType;
                MethodInfo invoke = handler.GetMethod("Invoke");
                var info = invoke.GetParameters();
                if (invoke.ReturnType != typeof(void) || info.Length < 2 || info[1].ParameterType != selfType ||
                    info.Any(p => p.ParameterType.IsByRef)) continue;
                var args = info.Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                var original = Expression.Invoke(args[0], args.Skip(1));
                var scope = Expression.Variable(scopeType, "scope");
                var instance = Expression.Constant(this);
                var body = Expression.Block(new[] { scope },
                    Expression.Assign(scope, Expression.Call(instance, beginName, null, args[1])),
                    Expression.TryFinally(original, Expression.Call(instance, endName, null, scope)));
                var bindTimer = Stopwatch.StartNew();
                Delegate callback = Expression.Lambda(handler, body, args).Compile();
                long compileMs = bindTimer.ElapsedMilliseconds;
                evt.AddEventHandler(null, callback);
                Logger.Info("[BME-Startup] " + evt.Name + " delegate=" + compileMs +
                    " ms; register=" + (bindTimer.ElapsedMilliseconds - compileMs) + " ms");
                newHooks.Add((evt, callback));
                installed++;
                Logger.Info("[BME-Casting] hooked " + hookType.Name + "." + evt.Name);
            }
            catch (Exception ex) { Logger.Info("[BME-Casting] hook failed " + evt.Name + ": " + ex.Message); }
        }
        return installed;
    }

    private void InstallCastingHooks()
    {
        int item = InstallScopedHook(typeof(On_Player), "ItemCheck", typeof(Player), typeof(CastingScope),
            nameof(BeginCasting), nameof(EndCasting));
        CastingHookReady = item > 0;
        int ai = 0;
        try
        {
            var projectileHooks = FindHookType("On_Projectile", typeof(Projectile).Namespace);
            ai = InstallScopedHook(projectileHooks, "AI_009_MagicMissiles", typeof(Projectile), typeof(ProjectileScope),
                nameof(BeginMissileAI), nameof(EndMissileAI));
        }
        catch (Exception ex) { Logger.Info("[BME-Casting] projectile hook discovery failed: " + ex.Message); }
        Logger.Info("[BME-Casting] ItemCheck=" + item + " MissileAI=" + ai +
            " (AI=0: only vanilla item-channel override available)");
    }

    // Scope the change to the actual native fire-axis comparison. Never force fire flags.
    private const float MinimumFireThreshold = 0.0005f;
    [ThreadStatic] private static FireAxisScope currentFireAxis;
    private bool deadZoneFailed;
    private bool deadZoneLogged;
    private int deadZoneWrites;
    private int deadZoneCalls;
    private long deadZoneLastReport;
    private PropertyInfo deadZoneField;
    private PropertyInfo deadZoneGetter;
    private MethodInfo deadZoneGetterMethod;

    public sealed class FireAxisScope
    {
        internal FireAxisScope Previous;
        internal bool Eligible;
        internal Action Restore;
    }

    private void InstallDeadZoneFix()
    {
        try
        {
            var inputHooks = FindHookType("On_VirtualControllerInputState");
            var axisHooks = FindHookType("On_GUIVirtualInputController");
            if (inputHooks == null || axisHooks == null) throw new InvalidOperationException("input hook types missing");
            var aim = inputHooks.GetEvent("get_AimAndUseEnabled", BindingFlags.Public | BindingFlags.Static);
            if (aim == null) throw new InvalidOperationException("AimAndUseEnabled hook missing");
            var ai = aim.EventHandlerType.GetMethod("Invoke");
            var ap = ai.GetParameters();
            if (ai.ReturnType != typeof(bool) || ap.Length != 2) throw new InvalidOperationException("unexpected AimAndUseEnabled signature");
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var state = ap[1].ParameterType;
            deadZoneField = state.GetProperty("_noFireDeadZone", flags);
            deadZoneGetter = state.GetProperty("NoFireDeadZone", flags);
            deadZoneGetterMethod = state.GetMethod("get_NoFireDeadZone", flags, null, Type.EmptyTypes, null);
            if (deadZoneField != null && (!deadZoneField.CanRead || !deadZoneField.CanWrite || deadZoneField.PropertyType != typeof(float))) deadZoneField = null;
            var aa = ap.Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            var result = Expression.Variable(typeof(bool), "result");
            var self = Expression.Constant(this);
            var aimBody = Expression.Block(new[] { result },
                Expression.Assign(result, Expression.Invoke(aa[0], aa.Skip(1))),
                Expression.Call(self, nameof(LowerFireThreshold), null, Expression.Convert(aa[1], typeof(object)), result), result);
            var aimCallback = Expression.Lambda(aim.EventHandlerType, aimBody, aa).Compile();
            var axis = FindHookEvents(axisHooks, "UpdateFireAxis").FirstOrDefault(e =>
            {
                if (e.Name != "UpdateFireAxis" && !e.Name.StartsWith("UpdateFireAxis_", StringComparison.Ordinal)) return false;
                var m = e.EventHandlerType.GetMethod("Invoke");
                var ps = m.GetParameters();
                return m.ReturnType == typeof(void) && ps.Length == 3 && ps[2].ParameterType == typeof(Microsoft.Xna.Framework.Vector2);
            });
            if (axis == null) throw new InvalidOperationException("UpdateFireAxis(Vector2) hook missing");
            var ax = axis.EventHandlerType.GetMethod("Invoke").GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
            var scope = Expression.Variable(typeof(FireAxisScope), "scope");
            var axisBody = Expression.Block(new[] { scope },
                Expression.Assign(scope, Expression.Call(self, nameof(BeginFireAxis), null, ax[2])),
                Expression.TryFinally(Expression.Invoke(ax[0], ax.Skip(1)), Expression.Call(self, nameof(EndFireAxis), null, scope)));
            var axisCallback = Expression.Lambda(axis.EventHandlerType, axisBody, ax).Compile();
            aim.AddEventHandler(null, aimCallback);
            newHooks.Add((aim, aimCallback));
            axis.AddEventHandler(null, axisCallback);
            newHooks.Add((axis, axisCallback));
            Logger.Info("[BME-DZFix] installed UpdateFireAxis + AimAndUseEnabled; field=" + (deadZoneField != null ? "proxy" : "runtime lookup"));
        }
        catch (Exception ex) { FailDeadZone(ex); }
    }

    public FireAxisScope BeginFireAxis(Microsoft.Xna.Framework.Vector2 axis)
    {
        var scope = new FireAxisScope { Previous = currentFireAxis };
        currentFireAxis = scope;
        if (deadZoneFailed || !DeadZoneProbeEnabled) return scope;
        try
        {
            if (Main.gameMenu || Main.myPlayer < 0 || Main.myPlayer >= 255) return scope;
            // Preserve zero/invalid input and original tool interactions.
            float lengthSquared = axis.X * axis.X + axis.Y * axis.Y;
            if (float.IsNaN(lengthSquared) || float.IsInfinity(lengthSquared) || lengthSquared < MinimumFireThreshold * MinimumFireThreshold) return scope;
            Player p = Main.player[Main.myPlayer];
            if (p == null || !p.active || p.dead) return scope;
            Item i = p.HeldItem;
            if (i == null || i.damage <= 0 || i.pick > 0 || i.axe > 0 || i.hammer > 0) return scope;
            scope.Eligible = true;
            deadZoneCalls++;
        }
        catch (Exception ex) { FailDeadZone(ex); }
        return scope;
    }

    public void LowerFireThreshold(object state, bool aimAndUse)
    {
        var scope = currentFireAxis;
        if (deadZoneFailed || scope == null || !scope.Eligible || !aimAndUse || scope.Restore != null) return;
        try
        {
            Func<float> read;
            Action<float> write;
            if (deadZoneField != null)
            {
                read = () => (float)deadZoneField.GetValue(state);
                write = v => deadZoneField.SetValue(state, v);
            }
            else
            {
                // No guessed pointer: resolve the named field from the live IL2CPP class.
                // Validate the offset against the exact getter disassembly and its value.
                if (!(state is IGameObject game) || game.Pointer == IntPtr.Zero) throw new InvalidOperationException("missing state object handle");
                IntPtr address = ResolveFireThreshold(game.Pointer);
                read = () => BitConverter.Int32BitsToSingle(System.Runtime.InteropServices.Marshal.ReadInt32(address));
                write = v => System.Runtime.InteropServices.Marshal.WriteInt32(address, BitConverter.SingleToInt32Bits(v));
                object value = deadZoneGetter != null ? deadZoneGetter.GetValue(state) : deadZoneGetterMethod?.Invoke(state, null);
                if (!(value is float observed) || observed != read()) throw new InvalidOperationException("native field/getter verification failed");
            }
            float original = read();
            if (float.IsNaN(original) || float.IsInfinity(original) || original < 0f || original > 1f) throw new InvalidOperationException("unexpected fire threshold " + original);
            if (original <= MinimumFireThreshold) return;
            scope.Restore = () => write(original);
            write(MinimumFireThreshold);
            if (read() != MinimumFireThreshold) throw new InvalidOperationException("threshold write verification failed");
            deadZoneWrites++;
            if (!deadZoneLogged)
            {
                deadZoneLogged = true;
                Logger.Info("[BME-DZFix] verified threshold " + original + " -> " + MinimumFireThreshold + "; scoped restore enabled");
            }
        }
        catch (Exception ex) { FailDeadZone(ex); }
    }

    public void EndFireAxis(FireAxisScope scope)
    {
        if (scope == null) return;
        try { scope.Restore?.Invoke(); }
        catch (Exception ex) { FailDeadZone(ex); }
        finally { currentFireAxis = scope.Previous; }
        if (scope.Eligible)
        {
            long now = Stopwatch.GetTimestamp();
            if (now - deadZoneLastReport >= Stopwatch.Frequency * 5)
            {
                deadZoneLastReport = now;
                Logger.Info("[BME-DZFix] eligible calls=" + deadZoneCalls + " verified writes=" + deadZoneWrites);
            }
        }
    }

    private void FailDeadZone(Exception ex)
    {
        if (deadZoneFailed) return;
        deadZoneFailed = true;
        Logger.Info("[BME-DZFix] disabled for session: " + ex.GetBaseException().Message);
    }

    [System.Runtime.InteropServices.DllImport("libil2cpp.so", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_object_get_class(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("libil2cpp.so", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern IntPtr il2cpp_class_get_field_from_name(IntPtr klass, string name);
    [System.Runtime.InteropServices.DllImport("libil2cpp.so", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private static extern UIntPtr il2cpp_field_get_offset(IntPtr field);

    private static IntPtr ResolveFireThreshold(IntPtr obj)
    {
        IntPtr klass = il2cpp_object_get_class(obj);
        if (klass == IntPtr.Zero) throw new InvalidOperationException("state class missing");
        IntPtr field = il2cpp_class_get_field_from_name(klass, "_noFireDeadZone");
        if (field == IntPtr.Zero) throw new InvalidOperationException("_noFireDeadZone not found");
        ulong offset = il2cpp_field_get_offset(field).ToUInt64();
        if (offset != 0x54) throw new InvalidOperationException("unexpected _noFireDeadZone offset " + offset);
        return IntPtr.Add(obj, (int)offset);
    }

    public bool BlockDirect(int x, int y)
    {
        if (!MinecartEnabled) return false;
        Tile tile = Framing.GetTileSafely(x, y);
        return tile.HasTile && tile.TileType == 314;
    }

    public bool BlockNearby() => MinecartEnabled;

    private void InstallMinecartHook(string name, bool direct)
    {
        int installed = 0;
        foreach (var evt in FindHookEvents(typeof(On_Player), name))
        {
            if (evt.Name != name && !evt.Name.StartsWith(name + "_")) continue;
            try
            {
                var handler = evt.EventHandlerType;
                var invoke = handler.GetMethod("Invoke");
                var info = invoke.GetParameters();
                if (info.Length < 2 || info[1].ParameterType != typeof(Player) ||
                    info.Any(p => p.ParameterType.IsByRef)) continue;
                var result = invoke.ReturnType;
                if (result != typeof(void) && result != typeof(bool)) continue;
                if (direct && (info.Length != 4 || info[2].ParameterType != typeof(int) ||
                    info[3].ParameterType != typeof(int))) continue;

                var args = info.Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                var original = Expression.Invoke(args[0], args.Skip(1));
                var instance = Expression.Constant(this);
                Expression blocked = direct
                    ? Expression.Call(instance, nameof(BlockDirect), null, args[2], args[3])
                    : Expression.Call(instance, nameof(BlockNearby), null);
                Expression body;
                if (result == typeof(void))
                    body = Expression.IfThenElse(blocked, Expression.Empty(), original);
                else
                    body = Expression.Condition(blocked, Expression.Constant(false), original);
                evt.AddEventHandler(null, Expression.Lambda(handler, body, args).Compile());
                installed++;
            }
            catch (Exception ex)
            {
                Logger.Info("[Minecart] Hook failed: " + evt.Name + " | " + ex);
            }
        }
        Logger.Info("[Minecart] " + name + " installed=" + installed);
    }

    private void InstallQuickBuff()
    {
        On_Player.QuickBuff += (orig, self) =>
        {
            bool previous = QuickBuffActive;
            QuickBuffActive = QuickBuffEnabled;
            try { orig(self); }
            finally { QuickBuffActive = previous; }
        };
        On_Player.GetHasAvailableBuff += (orig, self) =>
        {
            bool previous = QuickBuffActive;
            QuickBuffActive = QuickBuffEnabled;
            try { return orig(self); }
            finally { QuickBuffActive = previous; }
        };
        On_Player.QuickBuff_CanUseItem += FilterCanUseItem;
        On_Player.QuickBuff_ShouldUseItem += FilterShouldUseItem;
        Logger.Info("[BetterQuickBuff] Hooks installed.");
    }

    private static bool FilterCanUseItem(On_Player.orig_QuickBuff_CanUseItem orig,
        Player self, Item item, out int btype)
    {
        if (QuickBuffEnabled && (item == null || !item.favorited))
        {
            btype = 0;
            return false;
        }
        return orig(self, item, out btype);
    }

    private static bool FilterShouldUseItem(On_Player.orig_QuickBuff_ShouldUseItem orig,
        Player self, Item item, out int btype)
    {
        if (QuickBuffEnabled && (item == null || !item.favorited))
        {
            btype = 0;
            return false;
        }
        return orig(self, item, out btype);
    }

    private const float VanillaLimit = 1f / 0.6f;
    private float remembered = float.NaN;
    private float lastSaved = float.NaN;
    private float lastObserved = float.NaN;
    private bool? wasEnabled;
    private int settleFrames = 12;
    private bool inWorld;
    private bool reportedCamera;
    private bool reportedGui;
    private long lastChange;
    private string cachePath;

    private static bool ValidScale(float value) =>
        float.IsFinite(value) && value >= 0.399f && value <= 2.501f;

    private void ReadCameraCache()
    {
        try
        {
            string root = "/storage/emulated/0/Android/data/com.bunnyloader.potatolabs";
            if (!Directory.Exists(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                throw new IOException("Save root unavailable");
            cachePath = Path.Combine(root, "cain_bme_camera_zoom_v2.txt");
            if (File.Exists(cachePath) && float.TryParse(File.ReadAllText(cachePath),
                NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && ValidScale(v))
                remembered = lastSaved = v;
            Logger.Info("[BME-Camera] cache loaded=" + remembered + " path=" + cachePath);
        }
        catch (Exception ex) { Logger.Info("[BME-Camera] read failed: " + ex.Message); }
    }

    private void RecordCamera(float value)
    {
        if (!ValidScale(value)) return;
        if (ValidScale(remembered) && Math.Abs(remembered - value) < 0.0005f) return;
        remembered = value;
        lastChange = Stopwatch.GetTimestamp();
    }

    private void SaveCameraCache(bool force)
    {
        if (cachePath == null || !ValidScale(remembered)) return;
        if (ValidScale(lastSaved) && Math.Abs(lastSaved - remembered) < 0.0005f) return;
        if (!force && Stopwatch.GetTimestamp() - lastChange < Stopwatch.Frequency) return;
        try
        {
            string temp = cachePath + ".tmp";
            File.WriteAllText(temp, remembered.ToString("R", CultureInfo.InvariantCulture));
            File.Move(temp, cachePath, true);
            lastSaved = remembered;
            Logger.Info("[BME-Camera] saved raw=" + remembered);
        }
        catch (Exception ex)
        {
            Logger.Info("[BME-Camera] write failed: " + ex.Message);
            cachePath = null;
        }
    }

    internal static void WorldEntered()
    {
        if (loadedMod == null) return;
        WorldGeneration++;
        loadedMod.inWorld = false;
        loadedMod.wasEnabled = null;
        loadedMod.settleFrames = 12;
        loadedMod.lastObserved = float.NaN;
    }

    internal static void FlushCamera() => loadedMod?.SaveCameraCache(true);

    internal static void WorldLeaving()
    {
        if (loadedMod == null) return;
        loadedMod.SaveCameraCache(true);
        WorldEntered();
    }

    private void InstallCameraMemory()
    {
        ReadCameraCache();
        On_XNAWorldCameraSettings.ApplyCamera += (orig, self) =>
        {
            if (Main.gameMenu || self.IsNull)
            {
                if (inWorld) WorldLeaving();
                orig(self);
                return;
            }
            bool enabled = ZoomEnabled;
            float before = self.ZoomScale;
            if (!reportedCamera)
            {
                reportedCamera = true;
                Logger.Info("[BME-Camera] first ApplyCamera raw=" + before + " pixel=" + self.PixelScale + " enabled=" + enabled);
            }
            bool changed = wasEnabled.HasValue && wasEnabled.Value != enabled;
            if (!inWorld) { inWorld = true; settleFrames = 12; }
            if (changed)
            {
                if (!enabled)
                {
                    RecordCamera(ValidScale(lastObserved) ? lastObserved : before);
                    SaveCameraCache(true);
                    if (ValidScale(before) && before > VanillaLimit)
                    {
                        self.ZoomScale = VanillaLimit;
                        Logger.Info("[BME-Camera] disabled raw=" + before + " -> " + self.ZoomScale);
                    }
                }
                else if (ValidScale(remembered))
                {
                    self.ZoomScale = remembered;
                    Logger.Info("[BME-Camera] enabled restore raw=" + remembered + " actual=" + self.ZoomScale);
                }
                settleFrames = 0;
            }
            wasEnabled = enabled;
            bool settling = settleFrames > 0;
            bool restored = false;
            if (settling && --settleFrames == 0 && enabled && ValidScale(remembered))
            {
                self.ZoomScale = remembered;
                restored = true;
                Logger.Info("[BME-Camera] world restore raw=" + remembered + " actual=" + self.ZoomScale);
            }
            orig(self);
            float after = self.ZoomScale;
            if (changed || restored) Logger.Info("[BME-Camera] after ApplyCamera raw=" + after + " pixel=" + self.PixelScale);
            if (enabled && !settling && !changed && !restored)
            {
                RecordCamera(after);
                SaveCameraCache(false);
            }
            if (enabled && ValidScale(after)) lastObserved = after;
        };
        // Compare the GUI and the camera units without changing GUI behaviour.
        On_GUIZoom.ApplyPixelZoom += (orig, self, pixelScale, useBump) =>
        {
            orig(self, pixelScale, useBump);
            if (!Main.gameMenu && !reportedGui)
            {
                reportedGui = true;
                Logger.Info("[BME-Camera] GUI input=" + pixelScale + " displayed field=" + self.ZoomValue);
            }
        };
        Logger.Info("[BME-Camera] installed ApplyCamera; GUI observation only");
    }

    // Zoom: preserve the lightweight V1.1 typed hooks and menu guard.
    private void InstallZoom()
    {
        On_XNAWorldCameraSettings.get_MaxPixelScale += (orig, self) =>
        {
            float original = orig(self);
            bool enabled = ZoomEnabled;
            float result = !enabled || Main.gameMenu ? original : 1f / MinZoom;
            if (!Main.gameMenu && lastZoomState != (enabled ? 1 : 0))
            {
                lastZoomState = enabled ? 1 : 0;
                Logger.Info("[BME-Zoom] enabled=" + enabled + " original=" + original + " result=" + result);
            }
            return result;
        };
        On_XNAWorldCameraSettings.get_MinPixelScale += (orig, self) =>
        {
            float original = orig(self);
            return !ZoomEnabled || Main.gameMenu ? original : 1f / MaxZoom;
        };
        Logger.Info("[BetterZoom] Hooks installed.");
    }
}

public class FavoriteBuffFilter : GlobalItem
{
    public override bool CanUseItem(Item item, Player player)
    {
        return !cain_mobile.QuickBuffEnabled || !cain_mobile.QuickBuffActive || item.favorited;
    }
}

public class CameraMemoryLifecycle : ModSystem
{
    public override void OnWorldLoad() => cain_mobile.WorldEntered();
    public override void PreSaveAndQuit() => cain_mobile.FlushCamera();
    public override void OnWorldUnload() => cain_mobile.WorldLeaving();
}


internal static class BmeReflection
{
    internal static MemberInfo Find(Type type, string name, bool isStatic)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic |
            (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        return (MemberInfo)type.GetProperty(name, flags) ?? type.GetField(name, flags);
    }
    internal static object Read(MemberInfo member, object target)
    {
        if (member is PropertyInfo p) return p.GetValue(target);
        if (member is FieldInfo f) return f.GetValue(target);
        return null;
    }
    internal static bool Write(MemberInfo member, object target, object value)
    {
        if (member is PropertyInfo p && p.CanWrite) { p.SetValue(target, value); return true; }
        if (member is FieldInfo f && !f.IsInitOnly) { f.SetValue(target, value); return true; }
        return false;
    }
    internal static bool Writable(MemberInfo member) =>
        (member is PropertyInfo p && p.CanWrite) || (member is FieldInfo f && !f.IsInitOnly);
}

// Reward hook is only a notification. Never modify rewardItems or NPC dialogue.
// The next player update sees the state after the vanilla turn-in has returned.
public class AnglerResetPlayer : ModPlayer
{
    private static readonly MemberInfo FlagMember = BmeReflection.Find(typeof(Main), "anglerQuestFinished", true);
    private static readonly MemberInfo ListMember = BmeReflection.Find(typeof(Main), "anglerWhoFinishedToday", true);
    private int pendingFrames;
    private int pendingGeneration;
    private int pendingQuest;
    private string pendingName;
    private bool failed;
    private int lastGeneration = -1;

    private bool Eligible => cain_mobile.AnglerResetEnabled && !Main.gameMenu &&
        (Main.netMode == 0 || Main.netMode == 1 || Main.netMode == 3) && Player.whoAmI == Main.myPlayer && !Player.dead;

    public override void AnglerQuestReward(float rareMultiplier, List<Item> rewardItems)
    {
        if (!Eligible) return;
        pendingGeneration = cain_mobile.WorldGeneration;
        pendingName = Player.name;
        pendingQuest = Main.anglerQuest;
        pendingFrames = 120;
        failed = false;
        cain_mobile.FeatureLog("[BME-Angler] reward callback; items=" +
            (rewardItems == null ? -1 : rewardItems.Count) + "; waiting for vanilla completion");
    }

    private static GameList GetNativeList()
    {
        object raw = BmeReflection.Read(ListMember, null);
        if (raw is GameObject handle) return new GameList(handle);
        if (raw is IntPtr pointer) return new GameList(pointer);
        throw new InvalidOperationException("Unexpected completion list proxy: " +
            (raw == null ? "null" : raw.GetType().FullName));
    }

    public override void PostUpdate()
    {
        if (lastGeneration != cain_mobile.WorldGeneration)
        {
            lastGeneration = cain_mobile.WorldGeneration;
            failed = false;
            if (pendingGeneration != lastGeneration) pendingFrames = 0;
        }
        if (!Eligible || pendingGeneration != cain_mobile.WorldGeneration || pendingName != Player.name || pendingQuest != Main.anglerQuest)
        {
            pendingFrames = 0;
            return;
        }
        if (pendingFrames <= 0 || failed) return;
        pendingFrames--;
        try
        {
            if (!BmeReflection.Writable(FlagMember))
                throw new InvalidOperationException("Required native quest fields are unavailable");
            object flag = BmeReflection.Read(FlagMember, null);
            if (!(flag is bool finished)) throw new InvalidOperationException("Invalid completion flag");
            if (!finished)
            {
                if (pendingFrames == 0) cain_mobile.FeatureLog("[BME-Angler] skipped: no completed flag after reward");
                return;
            }
            // A guest only owns its local completion flag. The host's list is not
            // available to this client; the vanilla completion message is filtered below.
            if (Main.netMode == 1)
            {
                if (!BmeReflection.Write(FlagMember, null, false) ||
                    !(BmeReflection.Read(FlagMember, null) is bool guestFlag) || guestFlag)
                    throw new InvalidOperationException("Guest completion flag write not verified");
                pendingFrames = 0;
                cain_mobile.FeatureLog("[BME-Angler] reset verified; guest local flag=False; no host handshake");
                return;
            }
            if (ListMember == null)
                throw new InvalidOperationException("Native quest completion list unavailable");
            GameList list = GetNativeList();
            if (list.IsNull) throw new InvalidOperationException("Native quest completion list is null");
            int before = list.Count;
            // Match names exactly, never clear the list or touch other players.
            var matches = new List<int>();
            for (int i = 0; i < before; i++)
                if (string.Equals(GameString.Read(list[i]), pendingName, StringComparison.Ordinal)) matches.Add(i);
            if (matches.Count == 0)
            {
                if (pendingFrames == 0) cain_mobile.FeatureLog("[BME-Angler] skipped: player name absent in native list; count=" + before);
                return;
            }
            // All reads above must succeed before any state is changed.
            // Apply both changes on the game thread, and roll back on a managed failure.
            var removed = new List<(int Index, string Name)>();
            try
            {
                if (!BmeReflection.Write(FlagMember, null, false) ||
                    !(BmeReflection.Read(FlagMember, null) is bool afterFlag) || afterFlag)
                    throw new InvalidOperationException("Native completion flag write not verified");
                for (int i = matches.Count - 1; i >= 0; i--)
                {
                    int index = matches[i];
                    list.RemoveAt(index);
                    removed.Add((index, pendingName));
                }
                if (list.Count != before - matches.Count)
                    throw new InvalidOperationException("Native list count mismatch");
                for (int i = 0; i < list.Count; i++)
                    if (string.Equals(GameString.Read(list[i]), pendingName, StringComparison.Ordinal))
                        throw new InvalidOperationException("Native list still contains player");
            }
            catch
            {
                try
                {
                    for (int i = removed.Count - 1; i >= 0; i--)
                        list.Insert(removed[i].Index, GameString.New(removed[i].Name));
                }
                finally { BmeReflection.Write(FlagMember, null, true); }
                throw;
            }
            pendingFrames = 0;
            cain_mobile.FeatureLog("[BME-Angler] reset verified; removed=" + matches.Count +
                " list=" + before + "->" + list.Count + " finished=False; fish and rewards untouched");
        }
        catch (Exception ex)
        {
            pendingFrames = 0;
            failed = true;
            cain_mobile.FeatureLog("[BME-Angler] reset aborted: " + ex.GetType().Name + ": " + ex.Message);
        }
    }
}

// Vanilla message 75 reports the sender's daily Angler completion. Do not
// send that one notification while the local guest has opted into repeat quests.
// Leave all reward, item, quest selection (74), and lifetime count (76) traffic alone.
// This is a client-side alternative to changing the character name; it cannot
// erase a completion already stored by an unmodified host.
public class AnglerClientSystem : ModSystem
{
    public override bool HijackSendData(int whoAmI, int msgType, int remoteClient,
        int ignoreClient, Terraria.Localization.NetworkText text, int number,
        float number2, float number3, float number4, int number5, int number6, int number7)
    {
        if (msgType != 75 || Main.netMode != 1 || Main.gameMenu ||
            !cain_mobile.AnglerResetEnabled) return false;
        cain_mobile.FeatureLog("[BME-Angler] guest daily completion notification 75 skipped; lifetime count unchanged");
        return true;
    }
}
