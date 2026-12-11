using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using Quack.Attack.Runtime.DamageSources.Guns;
using Quack.Attack.Runtime.DamageSources.Guns.Magazines;
using Quack.Attack.Runtime.DamageSources.Guns.Chambering;
using Quack.Attack.Runtime.DamageSources.Ammo;
using Quack.Attack.Runtime.HitReceivers;
using Quack.Attack.Runtime.HitReceivers.Bullet;
using Quack.Attack.Runtime.HitReceivers.Explosion;
using Quack.Attack.Runtime.HitReceivers.Health;
using Quack.Attack.Runtime.GunActions;
using Quack.Attack.Runtime.Net;
using Quack.VR.Runtime;
using Quack.VR.Runtime.Interaction;
using Quack.VR.Runtime.Interaction.Hands;
using Quack.VR.Runtime.Player;
using UnityEngine;
using ZombieArmyVR.Configs;
using ZombieArmyVR.Core;
using ZombieArmyVR.Gameplay;
using ZombieArmyVR.Gameplay.Dispensers;
using ZombieArmyVR.Gameplay.Environment;
using ZombieArmyVR.Gameplay.Interaction;
using ZombieArmyVR.Gameplay.Health;
using ZombieArmyVR.Gameplay.Interactive;
using ZombieArmyVR.Gameplay.NarrativeEventSystem;
using ZombieArmyVR.Gameplay.Pickups;
using ZombieArmyVR.Gameplay.Satchel;
using ZombieArmyVR.Gameplay.TacticalVest;
using ZombieArmyVR.Gameplay.SlottableItems;
using ZombieArmyVR.Gameplay.Weapons.Explosives.Grenades;
using ZombieArmyVR.Gameplay.Weapons.Guns;
using ZombieArmyVR.Gameplay.Weapons.HitCulprits;
using ZombieArmyVR.Interaction;
using ZombieArmyVR.Net.Services;
using ZombieArmyVR.Net.Weapons;
using ZombieArmyVR.Player;
using ZombieArmyVR.Prototype;
using ZombieArmyVR.Utils;
using ZombieArmyVR.Zombie;

namespace ZombieArmyVR_TrueGear;

[BepInPlugin(Guid, "Zombie Army VR TrueGear", Version)]
public sealed class Plugin : BasePlugin
{
    public const string Guid = "TrueGear.ZombieArmyVR";
    public const string Version = "1.0.19";
    private const int EventCount = 79;
    private static Plugin? _instance;
    private static Feedback? _feedback;
    private static ConfigEntry<bool>? _enabled;
    private static ConfigEntry<bool>? _diagnostics;
    private static ConfigEntry<bool>? _traceInteractions;
    private static ConfigEntry<AmmoPouchPlacement>? _ammoPouchPosition;
    private enum AmmoPouchPlacement { Auto, LeftAbdomen, RightAbdomen, LeftChest, RightChest }
    private enum AmmoPouchHeight { Abdomen, Chest }
    private static ConfigEntry<AmmoPouchHeight>? _ammoPouchHeight;
    private static readonly Dictionary<string, int> TraceCounts = new();
    private static int _traceTotal;
    private Harmony? _harmony;
    private static int _errors;
    private static int _generation;
    private static int _healthGeneration;
    private static nint _localIdentity;

    // At most two held transactions. Release stays silent but always advances state.
    private static readonly Dictionary<nint, Held> HeldHands = new();
    private static readonly Dictionary<nint, GunBinding> GunBindings = new();
    private static readonly Dictionary<nint, MagazineAction> Insertions = new();
    private static readonly Dictionary<nint, MagazineAction> Ejections = new();
    private static readonly Dictionary<nint, ButtonAction> ButtonEjections = new();
    private static readonly Dictionary<nint, StorageTake> StorageTakes = new();
    // Strong wrappers prevent native pointer recycling while an action remains in the ledger.
    private static readonly Dictionary<(string, nint), Il2CppObjectBase> Completed = new();
    private static readonly Queue<(string, nint)> CompletedOrder = new();
    [ThreadStatic] private static PickScope? _pick;
    [ThreadStatic] private static ThrowScope? _throw;
    [ThreadStatic] private static AnchorInputScope? _anchorInput;
    [ThreadStatic] private static EjectActionScope? _ejectAction;
    [ThreadStatic] private static GrabAttemptScope? _grabAttempt;
    [ThreadStatic] private static SatchelStoreScope? _satchelStore;
    private static readonly Dictionary<nint, LoadingHand> LoadingHands = new();
    private static readonly Dictionary<(nint Loader, nint Item), DirectLoadState> DirectInsertions = new();
    private static readonly Dictionary<nint, ManualEject> ManualEjections = new();
    private static readonly BoltGrip?[] BoltGrips = new BoltGrip?[2];
    [ThreadStatic] private static BoltState? _bolt;
    [ThreadStatic] private static int _firingDepth;

    public override void Load()
    {
        if (_instance != null) throw new InvalidOperationException("Plugin is already registered.");
        _instance = this;
        TraceCounts.Clear(); _traceTotal = 0;
        _enabled = Config.Bind("General", "Enabled", true, "Enable TrueGear feedback. Silent release still maintains action state.");
        _diagnostics = Config.Bind("General", "LogEvents", false, "Log confirmed gameplay events; this does not confirm hardware playback.");
        _traceInteractions = Config.Bind("Diagnostics", "TraceInteractions", false, "Bounded interaction diagnostics, including manual bolt tracking. Maximum 96 lines per session.");
        _ammoPouchPosition = Config.Bind("Storage", "AmmoPouchPosition", AmmoPouchPlacement.Auto, "Auto reads the actual local pouch side when its verified vest frame is available; otherwise Left. Explicit LeftAbdomen, RightAbdomen, LeftChest or RightChest overrides.");
        _ammoPouchHeight = Config.Bind("Storage", "AmmoPouchHeight", AmmoPouchHeight.Abdomen, "Height preset for Auto side detection: Abdomen or Chest. This does not modify game belt settings.");
        _feedback = new Feedback(message => Log.LogInfo(message)) { LogEvents = _diagnostics.Value };
        try
        {
            _harmony = Harmony.CreateAndPatchAll(typeof(Plugin), Guid);
            _feedback.Start();
            var assembly = typeof(Plugin).Assembly.Location;
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly)));
            Log.LogInfo($"Loaded {Version}; DLL SHA256={hash}; hooks={_harmony.GetPatchedMethods().Count()}; catalog={EventCount}; AppID=2058030.");
        }
        catch
        {
            new Harmony(Guid).UnpatchSelf();
            _feedback.Dispose(); _feedback = null; _instance = null;
            ResetState();
            throw;
        }
    }

    public override bool Unload()
    {
        _harmony?.UnpatchSelf();
        _feedback?.Dispose(); _feedback = null;
        ResetState(); _instance = null;
        return true;
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception error) { LogPatchError(error); }
    }

    private static void LogPatchError(Exception error)
    {
        if (++_errors <= 8)
            try { _instance?.Log.LogWarning("[TrueGear isolated error] " + error.GetType().Name + ": " + error.Message); } catch { }
    }

    private static void Observed(string name)
    {
        if (_diagnostics?.Value != true) return;
        try { _instance?.Log.LogInfo("[TrueGear confirmed] " + name + "; device playback unverified"); } catch { }
    }

    private static void Play(string name)
    {
        Observed(name);
        if (_enabled?.Value != false) _feedback?.Play(name);
    }

    private static void PlayHands(int hands, string suffix)
    {
        if ((hands & 1) != 0) Play("LeftHand" + suffix);
        if ((hands & 2) != 0) Play("RightHand" + suffix);
    }

    private static void PlayAmmoPouch(bool stored)
    {
        var placement = _ammoPouchPosition?.Value ?? AmmoPouchPlacement.Auto;
        bool left = placement == AmmoPouchPlacement.LeftAbdomen || placement == AmmoPouchPlacement.LeftChest;
        bool chest = placement == AmmoPouchPlacement.LeftChest || placement == AmmoPouchPlacement.RightChest;
        if (placement == AmmoPouchPlacement.Auto)
        {
            chest = _ammoPouchHeight?.Value == AmmoPouchHeight.Chest;
            if (!TryCurrentAmmoPouchSide(out left))
            {
                left = true; // User verified the pouch is on the left in this installation.
                TraceInteraction("ammo-pouch-frame", "current local pouch body frame unavailable; using left-side fallback");
            }
        }
        string prefix = left ? (chest ? "AmmoPouchLeftChest" : "AmmoPouchLeft") : (chest ? "AmmoPouchChest" : "AmmoPouch");
        Play(prefix + (stored ? "Store" : "Take"));
    }
    
    private static bool TryCurrentAmmoPouchSide(out bool left)
    {
        left = true;
        try
        {
            var player = Local();
            if (player == null || !NetworkPlayerService.TryGetLocalPlayerLoadoutManager(out var loadout) || loadout == null ||
                !loadout.IsLoadoutInitialized || loadout.loadingMissionLoadout ||
                !Same(loadout.PlayerBehaviour, player) || loadout.AmmoPouch == null) return false;
            var pouch = loadout.AmmoPouch;
            var vest = pouch.GetComponentInParent<TacticalVest>();
            if (vest == null || !Same(vest.playerNetworkObject, loadout.NetworkObject) ||
                vest.leftHipPivot == null || vest.rightHipPivot == null) return false;
    
            // The native vest layout changes both pivots' height and yaw. Their midpoint
            // supplies the layout reference; actual prefab/garment alignment still needs
            // runtime calibration. Never use camera.forward or
            // Transform.InverseTransformPoint (negative parent scales would flip side).
            var lp = vest.leftHipPivot.position;
            var rp = vest.rightHipPivot.position;
            var pp = pouch.transform.position;
            var right = vest.transform.right; // rotation-derived direction, ignores scale
            if (!PouchFinite(lp) || !PouchFinite(rp) || !PouchFinite(pp) || !PouchFinite(right)) return false;
            float axisSq = right.x * right.x + right.z * right.z;
            if (!float.IsFinite(axisSq) || axisSq <= 0.000001f) return false;
            float side = (pp.x - (lp.x + rp.x) * 0.5f) * right.x + (pp.z - (lp.z + rp.z) * 0.5f) * right.z;
            side /= MathF.Sqrt(axisSq);
            if (!float.IsFinite(side) || Math.Abs(side) <= 0.0001f) return false;
            if (!Same(Local(), player) || !NetworkPlayerService.TryGetLocalPlayerLoadoutManager(out var currentLoadout) ||
                !Same(currentLoadout, loadout) || !Same(loadout.AmmoPouch, pouch)) return false;
            left = side < 0;
            TraceInteraction(left ? "ammo-pouch-auto-left" : "ammo-pouch-auto-right", "matched local pouch/vest frame; side read from current geometry");
            return true;
        }
        catch { return false; } // Missing/destroyed Unity objects are an unavailable frame.
    }
    
    private static bool PouchFinite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    

    private static void TraceInteraction(string code, string message)
    {
        if (_traceInteractions?.Value != true || _traceTotal >= 96) return;
        TraceCounts.TryGetValue(code, out int count);
        if (count >= 8 || count == 0 && TraceCounts.Count >= 32) return;
        TraceCounts[code] = count + 1; _traceTotal++;
        try { _instance?.Log.LogInfo("[TrueGear trace] " + code + ": " + message); } catch { }
    }

    private static bool Same(Il2CppObjectBase? a, Il2CppObjectBase? b) => a != null && b != null && a.Pointer == b.Pointer;

    private static PlayerBehaviour? Local()
    {
        if (!NetworkPlayerService.TryGetLocalPlayerBehaviour(out var player) || player == null)
        {
            if (_localIdentity != 0) { InvalidateActions(); _localIdentity = 0; }
            return null;
        }
        if (_localIdentity != player.Pointer)
        {
            ResetState();
            _localIdentity = player.Pointer;
        }
        return player;
    }

    private static int LocalHand(GrabbyHand? hand)
    {
        var player = Local();
        if (player == null || hand == null) return 0;
        if (Same(hand, player.LeftGrabbyHand)) return 1;
        return Same(hand, player.RightGrabbyHand) ? 2 : 0;
    }

    private static int ObjectHands(GrabbableObject? item)
    {
        if (item == null) return 0;
        int result = 0;
        var anchors = item.GrabAnchors;
        if (anchors == null) return 0;
        for (int i = 0; i < anchors.Length; i++)
        {
            var anchor = anchors[i];
            if (anchor != null && anchor.IsGrabbed) result |= LocalHand(anchor.GrabbingHand);
        }
        return result;
    }

    private static int ReceiverHands(GrabbableObject? item, nint receiver)
    {
        if (item == null || receiver == 0) return 0;
        int result = 0;
        var anchors = item.GrabAnchors;
        if (anchors == null) return 0;
        for (int i = 0; i < anchors.Length; i++)
        {
            var anchor = anchors[i];
            if (anchor == null || !anchor.IsGrabbed) continue;
            var inputs = anchor.grabbableInputReceivers;
            if (inputs == null) continue;
            for (int j = 0; j < inputs.Length; j++)
                if (inputs[j] != null && inputs[j].Pointer == receiver) { result |= LocalHand(anchor.GrabbingHand); break; }
        }
        return result;
    }

    private static bool Once(string channel, Il2CppObjectBase action)
    {
        var key = (channel, action.Pointer);
        if (Completed.ContainsKey(key)) return false;
        Completed.Add(key, action); CompletedOrder.Enqueue(key);
        while (CompletedOrder.Count > 256) Completed.Remove(CompletedOrder.Dequeue());
        return true;
    }

    private static void ResetState()
    {
        InvalidateActions();
        _healthGeneration++;
        _localIdentity = 0;
        Completed.Clear(); CompletedOrder.Clear();
    }

    // Health confirmations have a separate lifetime: clearing them here could replay the
    // same health change if SDK/logging reenters while a downed transition is submitted.
    private static void InvalidateActions()
    {
        _generation++;
        HeldHands.Clear(); GunBindings.Clear(); Insertions.Clear(); Ejections.Clear(); ButtonEjections.Clear(); StorageTakes.Clear();
        _pick = null; _throw = null; _anchorInput = null; _ejectAction = null;
        _grabAttempt = null; _satchelStore = null; Array.Clear(SyringeMotions);
        LoadingHands.Clear(); DirectInsertions.Clear(); ManualEjections.Clear(); Array.Clear(BoltGrips); _bolt = null;
        LeverCycles.Clear(); AmmoReturnCycles.Clear(); _ammoReturnScope = null;
        _pickupInput = default; _pickupDrop = null;
        _scriptTeleport = null; _dropTeleport = null; _teleportInput = null; _locomotionTeleport = null;
    }

    private sealed record Held(GrabbableObject Item, GrabAnchor Anchor);
    private sealed record GunBinding(Gun Gun, string Category);
    private class ActionState { public int Hands; public string Name = ""; public int Generation = _generation; public bool Consumed; }
    private sealed class ShotState : ActionState { public int PreviousDepth; public bool ScopeClosed; }
    private sealed class LoadingHand : ActionState { public GrabbableObject Item = null!; public Il2CppObjectBase Payload = null!; public Gun? Gun; }
    private sealed class AmmoLoadState : ActionState { public AbstractAmmunitionProvider Magazine = null!; public Il2CppObjectBase Payload = null!; public GrabbableObject Item = null!; public int BeforeCount; public AmmunitionClip? Clip; }
    private sealed class DirectLoadState : ActionState { public DirectChamberLoader Loader = null!; public LoadableAmmunition Item = null!; public Chamber Chamber = null!; public Ammunition? Before; }
    private sealed class ManualEject : ActionState { public Chamber Chamber = null!; public Ammunition Ammo = null!; }
    private sealed class ClearState : ActionState
    {
        public Ammunition Ammo = null!;
        public BoltState? BoltFrame;
        public bool SharesConfirmedPull;
    }
    private enum BoltStroke { None, Pull, Push }
    private sealed class BoltGrip : ActionState
    {
        public GrabbableObject Item = null!;
        public GrabAnchor Anchor = null!;
        public GrabbyHand Hand = null!;
        public readonly Dictionary<nint, BoltPart> Parts = new();
        public BoltStroke LastStroke;
        public long? ReleasedAt;
    }
    private sealed class BoltPart
    {
        public Il2CppObjectBase Source = null!;
        public GrabbableObject? Weapon;
        public Chamber? Chamber;
        public bool ReturnArmed;
        public Il2CppObjectBase? ReturnThreshold;
        public Il2CppObjectBase? MovedPastReset;
        public Il2CppObjectBase? MotionSource;
    }
    private sealed class BoltState : ActionState
    {
        public BoltState? Parent;
        public BoltGrip? Grip;
        public BoltPart? Part;
        public bool Returning;
        public int EjectedHands;
        public Chamber? Chamber;
        public Ammunition? BeforeAmmo;
        public ThresholdGunActionSequences? Threshold;
        public LockableGunSlideBehaviour.ThresholdSetting? SlideThreshold;
        public SequentialBoltMovementBehaviour.RestrictionSetting.ThresholdSetting? PullThreshold, PushThreshold;
        public bool BeforePull, BeforePush;
        public Vector3Restriction? Travel;
        public SequentialBoltMovementBehaviour? SequentialTravel;
        public bool SequentialHasRound;
        public float BeforeTravel = float.NaN, ResetTravel = float.NaN;
    }
    private sealed class HealthState : ActionState
    {
        public PlayerBehaviour Player = null!; public HealthChange Change = null!; public float Old, New; public float? Angle; public bool Heal;
        public PlayerHealthBehaviour? Health; public bool CouldBecomeDowned; public bool LocalRecipient; public bool ZombieMelee;
    }
    private sealed class SlotState : ActionState { public GrabbableObject Item = null!; public GrabSlot Slot = null!; public GrabEvent? Grab; }
    private sealed class MagazineAction : ActionState { public MagazinePort Port = null!; public Magazine Item = null!; }
    private sealed class MeleeState : ActionState { public bool Before; }
    private sealed class LifeState : ActionState { public bool Before; }
    private sealed class PickScope { public PickScope? Parent; public GrabSlot Slot = null!; public GrabEvent Event = null!; public int Generation; }
    private sealed class ThrowScope : ActionState
    {
        public ThrowScope? Parent;
        public GrabbableAutoThrowBehaviour Source = null!;
        public GrabbableObject? Item;
        public PlayerBehaviour? Player;
        public bool Claimed;
    }
    private sealed class AnchorInputScope { public AnchorInputScope? Parent; public GrabAnchor Anchor = null!; public int Hands; public int Generation; }
    private sealed class EjectActionScope { public EjectActionScope? Parent; public MagazinePortEjectGunAction Action = null!; }
    private sealed class ButtonAction : ActionState { public MagazinePort Port = null!; public Magazine Item = null!; public GunActionSequence Sequence = null!; }
    private sealed class GrabAttemptScope
    {
        public GrabAttemptScope? Parent;
        public GrabbyHand Hand = null!;
        public int Hands, Generation;
    }
    private sealed class StorageTake : ActionState
    {
        public GrabbableObject Item = null!;
        public GrabbyHand Hand = null!;
        public Il2CppObjectBase Owner = null!;
        public SatchelSlot? Slot;
        public GrabAttemptScope Attempt = null!;
    }
    private sealed class SatchelStoreState : ActionState
    {
        public GrabbableObject Item = null!;
        public SatchelSlot Slot = null!;
        public SatchelBehaviour Owner = null!;
        public string ItemId = "";
        public bool Added;
    }
    private sealed class SatchelStoreScope { public SatchelStoreScope? Parent; public SatchelStoreState? State; }
    private static bool Valid(ActionState? state) => state != null && !state.Consumed && state.Generation == _generation;

    #region Successful firing, category shared across models
    private static string? Category(GunTypes kind)
    {
        int flags = (int)kind;
        if (flags <= 0 || (flags & ~126) != 0) return null;
        if ((kind & GunTypes.Shotgun) != 0) return "Shotgun";
        if ((kind & GunTypes.Sniper) != 0) return "Sniper";
        if ((kind & GunTypes.Smg) != 0) return "SMG";
        if ((kind & GunTypes.Sidearm) != 0) return "Pistol";
        if ((kind & GunTypes.Heavy) != 0) return "Heavy";
        return (kind & GunTypes.Automatic) != 0 ? "Rifle" : null;
    }

    private static GunBinding? BindGun(Gun gun)
    {
        Local();
        if (GunBindings.TryGetValue(gun.Pointer, out var cached)) return cached;
        var config = GunDesignationConfig.Instance;
        string? category = config == null ? null : Category(config.GetGunType(gun.GunTypeID));
        if (category == null || gun.GrabbableObject == null) return null;
        if (GunBindings.Count >= 128) GunBindings.Clear();
        var binding = new GunBinding(gun, category);
        GunBindings[gun.Pointer] = binding;
        return binding;
    }

    // A shot feeds every local hand actually holding this same weapon, including
    // its support grip. Trigger receivers no longer restrict feedback to one hand.
    private static int FiringHands(GrabbableObject? item)
    {
        if (item == null) return 0;
        var anchors = item.GrabAnchors;
        if (anchors == null) return 0;
        int hands = 0;
        for (int i = 0; i < anchors.Length; i++)
        {
            var anchor = anchors[i];
            if (anchor == null || !anchor.IsGrabbed || !Same(anchor.Owner, item)) continue;
            var hand = anchor.GrabbingHand;
            if (hand != null && Same(hand.CurrentlyGrabbedObject, item)) hands |= LocalHand(hand);
        }
        return hands;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(FiringBehaviour), nameof(FiringBehaviour.TryFire), new Type[] { })]
    private static void FirePrefix(FiringBehaviour __instance, out ShotState __state)
    {
        var capture = new ShotState { PreviousDepth = _firingDepth };
        _firingDepth++;
        Safe(() =>
        {
            if (__instance.gun == null) return;
            // An attempted shot ends provenance from an earlier hand-operated bolt.
            var chambers = __instance.gun.Chambers;
            if (chambers != null)
                for (int i = 0; i < chambers.Length; i++)
                {
                    var chamber = chambers[i];
                    if (chamber == null) continue;
                    ManualEjections.Remove(chamber.Pointer);
                    CancelBoltReturn(chamber);
                }
            var binding = BindGun(__instance.gun);
            if (binding == null) return;
            int hands = FiringHands(binding.Gun.GrabbableObject);
            capture.Hands = hands; capture.Name = binding.Category + "Fire"; capture.Generation = _generation;
        });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(FiringBehaviour), nameof(FiringBehaviour.TryFire), new Type[] { })]
    private static void FirePostfix(bool __result, ShotState? __state) => Safe(() =>
    {
        if (!__result || !Valid(__state)) return;
        __state!.Consumed = true;
        PlayHands(__state.Hands, __state.Name);
    });

    [HarmonyFinalizer, HarmonyPatch(typeof(FiringBehaviour), nameof(FiringBehaviour.TryFire), new Type[] { })]
    private static Exception? FireFinalizer(Exception? __exception, ShotState? __state)
    {
        if (__state != null && !__state.ScopeClosed) { _firingDepth = __state.PreviousDepth; __state.ScopeClosed = true; }
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Gun), nameof(Gun.OnDestroy), new Type[] { })]
    private static void GunDestroyPostfix(Gun __instance) => Safe(() => GunBindings.Remove(__instance.Pointer));
    #endregion

    #region Grabs and silent releases
    [HarmonyPostfix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.HandleAnchorGrabbed), new[] { typeof(GrabEvent) })]
    private static void GrabPostfix(GrabbableObject __instance, GrabEvent __0) => Safe(() =>
    {
        int hand = LocalHand(__0.Hand);
        if (hand == 0 || !Same(__0.Object, __instance) || __0.Anchor == null ||
            !Same(__0.Hand.CurrentlyGrabbedObject, __instance) || !Same(__0.Anchor.GrabbingHand, __0.Hand)) return;
        if (HeldHands.TryGetValue(__0.Hand.Pointer, out var held) && Same(held.Item, __instance) && Same(held.Anchor, __0.Anchor)) return;
        BoltGrips[hand - 1] = null;
        ClearAmmoStateForObject(__instance);
        HeldHands[__0.Hand.Pointer] = new Held(__instance, __0.Anchor); // Consume before SDK/log reentry.
        CompleteStorageTake(__instance, __0.Hand, hand);
        PlayHands(hand, "GrabItem");
    });

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.HandleAnchorReleased), new[] { typeof(ReleaseEvent) })]
    private static void ReleaseObjectPrefix(ReleaseEvent __0) => Safe(() =>
    {
        if (__0.Hand == null) return;
        MarkBoltReleased(__0);
        CancelSyringeMotion(__0);
        if (HeldHands.TryGetValue(__0.Hand.Pointer, out var held) && Same(held.Item, __0.Object)) HeldHands.Remove(__0.Hand.Pointer);
    });

    #endregion

    #region Collected map pickup release
    private enum PickupDropKind { AmmoBox, WeaponSkin, MissionItem }

    private sealed class PickupDrop : ActionState
    {
        public Pickup Pickup = null!;
        public GrabbableObject Item = null!;
        public GrabbyHand Hand = null!;
        public GrabAnchor Anchor = null!;
        public PlayerBehaviour Player = null!;
        public PickupDropKind Kind;
    }

    [ThreadStatic] private static (HandInputBehaviour? Source, PlayerBehaviour? Player) _pickupInput;
    [ThreadStatic] private static PickupDrop? _pickupDrop;

    [HarmonyPrefix, HarmonyPatch(typeof(HandInputBehaviour), nameof(HandInputBehaviour.UpdateInput), new[] { typeof(PlayerBehaviour) })]
    private static void PickupInputPrefix(HandInputBehaviour __instance, PlayerBehaviour __0,
        out (HandInputBehaviour? Source, PlayerBehaviour? Player) __state)
    {
        __state = _pickupInput;
        _pickupInput = (__instance, __0);
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(HandInputBehaviour), nameof(HandInputBehaviour.UpdateInput), new[] { typeof(PlayerBehaviour) })]
    private static Exception? PickupInputFinalizer(Exception? __exception, HandInputBehaviour __instance,
        (HandInputBehaviour? Source, PlayerBehaviour? Player) __state)
    {
        if (Same(_pickupInput.Source, __instance)) _pickupInput = __state;
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbyHand), nameof(GrabbyHand.Release), new[] { typeof(ReleaseContext), typeof(bool) })]
    private static void PickupReleasePrefix(GrabbyHand __instance, ReleaseContext? __0,
        out (PickupDrop? Previous, PickupDrop? Current) __state)
    {
        var previous = _pickupDrop;
        _pickupDrop = null;
        Safe(() => _pickupDrop = CapturePickupDrop(__instance, __0));
        __state = (previous, _pickupDrop);
    }

    private static PickupDrop? CapturePickupDrop(GrabbyHand hand, ReleaseContext? context)
    {
        var input = _pickupInput.Source;
        if (context != null || input == null || !Same(input.grabbyHand, hand) ||
            input.GripCapacitiveTouchValue != 0f ||
            input.toggleGrabState is not (HandInputBehaviour.ToggleGrabState.Empty or HandInputBehaviour.ToggleGrabState.AwaitingRelease)) return null;
        bool released = input.currentGrabType switch
        {
            GrabType.Grip => input.hasAttemptedGripGrab && input.GripValue < input.releaseThreshold,
            GrabType.Trigger => input.hasAttemptedTriggerGrab && input.TriggerValue < input.releaseThreshold,
            _ => false
        };
        if (!released) return null;

        var player = Local();
        if (player == null || !Same(player, _pickupInput.Player) || LocalHand(hand) == 0) return null;
        var item = hand.CurrentlyGrabbedObject;
        var anchor = hand.CurrentlyGrabbedAnchor;
        if (item == null || anchor == null || !anchor.IsGrabbed || !Same(anchor.Owner, item) ||
            !Same(anchor.GrabbingHand, hand) || (_throw != null && Same(_throw.Item, item))) return null;
        var pickup = item.GetComponentInParent<Pickup>();
        if (pickup == null || !pickup.isCollected || !Same(pickup.GrabbableObject, item)) return null;

        PickupDropKind kind;
        if (pickup.TryCast<AmmoBox>() != null) kind = PickupDropKind.AmmoBox;
        else if (pickup.TryCast<MissionPickup>() != null) kind = PickupDropKind.MissionItem;
        else if (pickup.TryCast<GunSkinPickup>() is { } skin)
        {
            // A successful native pickup can lack a matching saved skin entry.
            var id = skin.gunSkinPickupData?.SkinConfigurationId;
            if (string.IsNullOrEmpty(id) || skin.collectableService?.IsGunSkinPickupCollected(id) != true) return null;
            kind = PickupDropKind.WeaponSkin;
        }
        else return null;

        return new PickupDrop { Pickup = pickup, Item = item, Hand = hand, Anchor = anchor, Player = player, Kind = kind };
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabbyHand), nameof(GrabbyHand.Release), new[] { typeof(ReleaseContext), typeof(bool) })]
    private static Exception? PickupReleaseFinalizer(Exception? __exception,
        (PickupDrop? Previous, PickupDrop? Current) __state)
    {
        if (ReferenceEquals(_pickupDrop, __state.Current)) _pickupDrop = __state.Previous;
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Pickup), nameof(Pickup.Despawn), new[] { typeof(ReleaseEvent) })]
    private static void PickupDespawnPostfix(Pickup __instance, ReleaseEvent __0) => Safe(() =>
    {
        var drop = _pickupDrop;
        if (drop == null || !Valid(drop) || __0 == null || !__0.WasDropped ||
            !Same(__instance, drop.Pickup) || !Same(__0.Object, drop.Item) || !Same(__0.Hand, drop.Hand) ||
            !Same(__0.Anchor, drop.Anchor) || !Same(Local(), drop.Player) || LocalHand(drop.Hand) == 0 || !Valid(drop)) return;
        // Native Release creates a default context for the event even when the input call passed null.
        var context = __0.ReleaseContext;
        if (context != null && (context.Invoker != ReleaseContext.InvokerType.None || context.ReleasedToGrabSlot)) return;
        drop.Consumed = true;
        switch (drop.Kind)
        {
            case PickupDropKind.AmmoBox:
                TraceInteraction("ammo-box-release", "completed manual release of a local map ammo box");
                PlayAmmoPouch(true);
                break;
            case PickupDropKind.WeaponSkin:
                Play("WeaponSkinCollect");
                break;
            case PickupDropKind.MissionItem:
                Play("MissionItemCollect");
                break;
        }
    });
    #endregion

    #region Real body slots, operation hand distinct from body location
    private static string? BodySlot(GrabSlot slot)
    {
        Local();
        if (!NetworkPlayerService.TryGetLocalPlayerLoadoutManager(out var loadout) || loadout == null || !loadout.IsLoadoutInitialized || loadout.loadingMissionLoadout) return null;
        var data = loadout.GunSlotsData;
        if (data == null) return null;
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] == null || !Same(data[i].GrabSlot, slot)) continue;
            return data[i].WeaponSlot switch
            {
                PlayerLoadoutManager.GunSlotType.LeftHip => "LeftWaist",
                PlayerLoadoutManager.GunSlotType.RightHip => "RightWaist",
                PlayerLoadoutManager.GunSlotType.LeftShoulder => "LeftBack",
                PlayerLoadoutManager.GunSlotType.RightShoulder => "RightBack",
                _ => null
            };
        }
        return null;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.Attach), new[] { typeof(GrabbableObject), typeof(GrabSlot.AttachContext) })]
    private static void SlotStorePrefix(GrabSlot __instance, GrabbableObject __0, GrabSlot.AttachContext __1, out SlotState? __state)
    {
        SlotState? state = null;
        Safe(() =>
        {
            if (__0 == null || __1.Invoker != GrabSlot.AttachContext.InvokerType.PlayerInvoked || Same(__instance.CurrentGrabbableObject, __0)) return;
            string? body = BodySlot(__instance);
            if (body == null) return;
            state = new SlotState { Item = __0, Slot = __instance, Name = body + "Store" };
        }); __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.Attach), new[] { typeof(GrabbableObject), typeof(GrabSlot.AttachContext) })]
    private static void SlotStorePostfix(SlotState? __state) => Safe(() =>
    {
        if (!Valid(__state) || !Same(__state!.Slot.CurrentGrabbableObject, __state.Item) || !Same(__state.Item.GrabSlot, __state.Slot)) return;
        __state.Consumed = true;
        Play(__state.Name);
    });

    [HarmonyPrefix, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.HandleObjectPickedUp), new[] { typeof(GrabEvent) })]
    private static void SlotPickPrefix(GrabSlot __instance, GrabEvent __0, out PickScope __state)
    {
        // Refresh the player before recording the pick, so a player change cannot clear this scope during Detach.
        Safe(() => Local());
        _pick = __state = new PickScope { Parent = _pick, Slot = __instance, Event = __0, Generation = _generation };
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.HandleObjectPickedUp), new[] { typeof(GrabEvent) })]
    private static Exception? SlotPickFinalizer(Exception? __exception, PickScope? __state)
    { if (__state != null && ReferenceEquals(_pick, __state)) _pick = __state.Parent; return __exception; }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.Detach), new[] { typeof(GrabSlot.DetachContext) })]
    private static void SlotTakePrefix(GrabSlot __instance, GrabSlot.DetachContext __0, out SlotState? __state)
    {
        SlotState? state = null;
        Safe(() =>
        {
            if (__0.Invoker != GrabSlot.DetachContext.InvokerType.PlayerInvoked || __instance.CurrentGrabbableObject == null) return;
            string? body = BodySlot(__instance); if (body == null) return;
            var item = __instance.CurrentGrabbableObject;
            GrabEvent? grab = null;
            if (_pick != null && _pick.Generation == _generation && Same(_pick.Slot, __instance) && Same(_pick.Event.Object, item)) grab = _pick.Event;
            state = new SlotState { Item = item, Slot = __instance, Grab = grab, Name = body + "Take" };
        }); __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(GrabSlot), nameof(GrabSlot.Detach), new[] { typeof(GrabSlot.DetachContext) })]
    private static void SlotTakePostfix(SlotState? __state) => Safe(() =>
    {
        if (!Valid(__state) || Same(__state!.Slot.CurrentGrabbableObject, __state.Item) || Same(__state.Item.GrabSlot, __state.Slot)) return;
        __state.Consumed = true;
        if (__state.Grab != null && !Once("slot-take-grab", __state.Grab)) return;
        Play(__state.Name);
    });
    #endregion

    #region Ammo pouch and virtual satchel inventory
    private static bool LocalAmmoPouch(NetworkGrabbableAmmunitionBag pouch)
    {
        if (Local() == null) return false;
        return NetworkPlayerService.TryGetLocalPlayerLoadoutManager(out var loadout) && loadout != null &&
            Same(loadout.AmmoPouch, pouch);
    }

    private static SatchelBehaviour? LocalSatchel(SatchelSlot slot)
    {
        if (Local() == null || !NetworkPlayerService.TryGetLocalPlayerSatchelBehaviour(out var satchel) || satchel == null) return null;
        var slots = satchel.Slots;
        if (slots == null) return null;
        for (int i = 0; i < slots.Length; i++)
            if (Same(slots[i], slot)) return satchel;
        return null;
    }

    private static void CancelStorageAttempt(GrabAttemptScope scope)
    {
        foreach (var state in StorageTakes.Values.Where(state => ReferenceEquals(state.Attempt, scope)).ToArray())
        {
            if (!StorageTakes.TryGetValue(state.Item.Pointer, out var current) || !ReferenceEquals(current, state)) continue;
            state.Consumed = true;
            StorageTakes.Remove(state.Item.Pointer);
        }
    }

    // Getters can spawn and debit inventory before an asynchronous grab succeeds.
    // Keep their provenance until this exact hand actually acquires the returned object.
    private static void RecordStorageTake(GrabbableObject? item, Il2CppObjectBase owner, SatchelSlot? slot, string name)
    {
        var scope = _grabAttempt;
        if (item == null || scope == null || scope.Hands == 0 || scope.Generation != _generation) return;
        if (StorageTakes.Count >= 128) StorageTakes.Remove(StorageTakes.Keys.First());
        var state = new StorageTake { Item = item, Hand = scope.Hand, Hands = scope.Hands, Owner = owner,
            Slot = slot, Name = name, Attempt = scope };
        StorageTakes[item.Pointer] = state;
    }

    private static void CompleteStorageTake(GrabbableObject item, GrabbyHand hand, int hands)
    {
        if (!StorageTakes.TryGetValue(item.Pointer, out var state)) return;
        bool sourceIsLocal = state.Slot != null ? Same(LocalSatchel(state.Slot), state.Owner) :
            state.Owner is NetworkGrabbableAmmunitionBag pouch && LocalAmmoPouch(pouch);
        bool confirmed = Valid(state) && sourceIsLocal && Same(state.Item, item) && Same(state.Hand, hand) && state.Hands == hands;
        // A different hand taking this object ends its old provenance as well.
        StorageTakes.Remove(item.Pointer); state.Consumed = true;
        if (!confirmed) return;
        if (state.Name == "AmmoPouchTake") PlayAmmoPouch(false); else Play(state.Name);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbyHand), nameof(GrabbyHand.AttemptGrab), new[] { typeof(GrabType) })]
    private static void AttemptGrabPrefix(GrabbyHand __instance, out GrabAttemptScope __state)
    {
        var scope = new GrabAttemptScope { Parent = _grabAttempt, Hand = __instance, Generation = _generation };
        Safe(() => { scope.Hands = LocalHand(__instance); scope.Generation = _generation; });
        scope.Parent = _grabAttempt;
        // An unknown/remote inner attempt must also block the outer local scope.
        _grabAttempt = scope; __state = scope;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(GrabbyHand), nameof(GrabbyHand.AttemptGrab), new[] { typeof(GrabType) })]
    private static void AttemptGrabPostfix(bool __result, GrabAttemptScope? __state) => Safe(() =>
    { if (!__result && __state != null) CancelStorageAttempt(__state); });

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabbyHand), nameof(GrabbyHand.AttemptGrab), new[] { typeof(GrabType) })]
    private static Exception? AttemptGrabFinalizer(Exception? __exception, GrabAttemptScope? __state)
    {
        Safe(() => { if (__exception != null && __state != null) CancelStorageAttempt(__state); });
        if (__state != null && ReferenceEquals(_grabAttempt, __state)) _grabAttempt = __state.Parent;
        return __exception;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(NetworkGrabbableAmmunitionBag), nameof(NetworkGrabbableAmmunitionBag.Quack_VR_Runtime_Interaction_Hands_IGrabbable_GetGrabbableObject), new Type[] { })]
    private static void AmmoPouchObjectPostfix(NetworkGrabbableAmmunitionBag __instance, GrabbableObject? __result) => Safe(() =>
    {
        if (__result != null && _grabAttempt != null && LocalAmmoPouch(__instance))
            RecordStorageTake(__result, __instance, null, "AmmoPouchTake");
    });

    [HarmonyPostfix, HarmonyPatch(typeof(SatchelSlot), nameof(SatchelSlot.GetGrabbableObject), new Type[] { })]
    private static void SatchelObjectPostfix(SatchelSlot __instance, GrabbableObject? __result) => Safe(() =>
    {
        if (__result == null || _grabAttempt == null) return;
        var owner = LocalSatchel(__instance);
        if (owner != null) RecordStorageTake(__result, owner, __instance, "SatchelTake");
    });

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.NotifyGrabProcessCancelled), new Type[] { })]
    private static void StorageGrabCancelledPrefix(GrabbableObject __instance) => Safe(() => { StorageTakes.Remove(__instance.Pointer); ClearAmmoStateForObject(__instance); });

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.OnDestroy), new Type[] { })]
    private static void StorageObjectDestroyPrefix(GrabbableObject __instance) => Safe(() => { StorageTakes.Remove(__instance.Pointer); ClearAmmoStateForObject(__instance); });

    [HarmonyPrefix, HarmonyPatch(typeof(SatchelSlot), nameof(SatchelSlot.Attach), new[] { typeof(GrabbableObject), typeof(GrabSlot.AttachContext) })]
    private static void SatchelStorePrefix(SatchelSlot __instance, GrabbableObject __0, GrabSlot.AttachContext __1, out SatchelStoreScope __state)
    {
        var scope = new SatchelStoreScope { Parent = _satchelStore };
        Safe(() =>
        {
            if (__0 == null || __1.Invoker != GrabSlot.AttachContext.InvokerType.PlayerInvoked) return;
            var owner = LocalSatchel(__instance);
            if (owner == null || !GrabbableObjectSlottableItemLookup.TryGetSlottableItemComponent(__0, out SlottableItem item) || item == null) return;
            string id = item.SlottableItemTypeID;
            if (string.IsNullOrEmpty(id)) return;
            scope.State = new SatchelStoreState { Item = __0, Slot = __instance, Owner = owner, ItemId = id };
        });
        // Even a rejected inner attach gets its own scope, so it cannot mark its parent.
        scope.Parent = _satchelStore;
        _satchelStore = scope; __state = scope;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SatchelBehaviour), nameof(SatchelBehaviour.HandleSatchelItemAdded), new[] { typeof(SatchelSlot), typeof(string), typeof(GrabSlot.AttachContext) })]
    private static void SatchelAddedPostfix(SatchelBehaviour __instance, SatchelSlot __0, string __1, GrabSlot.AttachContext __2) => Safe(() =>
    {
        var state = _satchelStore?.State;
        if (!Valid(state) || __2.Invoker != GrabSlot.AttachContext.InvokerType.PlayerInvoked ||
            !Same(state!.Owner, __instance) || !Same(state.Slot, __0) || !string.Equals(state.ItemId, __1, StringComparison.Ordinal) ||
            !string.Equals(__0.CurrentHeldSlottableItemId, state.ItemId, StringComparison.Ordinal) || !Same(LocalSatchel(__0), __instance)) return;
        if (Valid(state)) state.Added = true;
    });

    [HarmonyPostfix, HarmonyPatch(typeof(SatchelSlot), nameof(SatchelSlot.Attach), new[] { typeof(GrabbableObject), typeof(GrabSlot.AttachContext) })]
    private static void SatchelStorePostfix(SatchelStoreScope? __state) => Safe(() =>
    {
        var state = __state?.State;
        if (!Valid(state) || !state!.Added || !string.Equals(state.Slot.CurrentHeldSlottableItemId, state.ItemId, StringComparison.Ordinal) ||
            !Same(LocalSatchel(state.Slot), state.Owner) || !Valid(state)) return;
        state.Consumed = true;
        // Reentry for this same physical item is one store; a same-type swap of a
        // distinct item remains a separate transaction even though its ID matches.
        for (var parent = __state!.Parent; parent != null; parent = parent.Parent)
            if (parent.State != null && Same(parent.State.Item, state.Item) && Same(parent.State.Slot, state.Slot)) parent.State.Consumed = true;
        Play("SatchelStore");
    });

    [HarmonyFinalizer, HarmonyPatch(typeof(SatchelSlot), nameof(SatchelSlot.Attach), new[] { typeof(GrabbableObject), typeof(GrabSlot.AttachContext) })]
    private static Exception? SatchelStoreFinalizer(Exception? __exception, SatchelStoreScope? __state)
    { if (__state != null && ReferenceEquals(_satchelStore, __state)) _satchelStore = __state.Parent; return __exception; }
    #endregion

    #region Magazine insertion and physical ejection completion
    [HarmonyPrefix, HarmonyPatch(typeof(GrabAnchor), nameof(GrabAnchor.DistributeInput), new[] { typeof(GrabbableInputData) })]
    private static void AnchorInputPrefix(GrabAnchor __instance, out AnchorInputScope __state)
    {
        var scope = new AnchorInputScope { Parent = _anchorInput, Anchor = __instance, Generation = _generation };
        Safe(() => { if (__instance.IsGrabbed && __instance.GrabbingHand != null && Same(__instance.GrabbingHand.CurrentlyGrabbedObject, __instance.Owner)) scope.Hands = LocalHand(__instance.GrabbingHand); scope.Generation = _generation; });
        _anchorInput = scope; __state = scope;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabAnchor), nameof(GrabAnchor.DistributeInput), new[] { typeof(GrabbableInputData) })]
    private static Exception? AnchorInputFinalizer(Exception? __exception, AnchorInputScope? __state)
    { if (__state != null && ReferenceEquals(_anchorInput, __state)) _anchorInput = __state.Parent; return __exception; }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.Quack_VR_Runtime_Interaction_Hands_IGrabbableInputReceiver_ReceiveInput), new[] { typeof(GrabbableInputData) })]
    private static void MagazineButtonPrefix(MagazinePort __instance, GrabbableInputData __0, out ButtonAction? __state)
    {
        ButtonAction? state = null;
        Safe(() =>
        {
            // Identity comes from this exact anchor input dispatch. It is persisted as a
            // port/sequence/item transaction, never as a thread scope spanning a yield.
            if (__instance.isReleaseButtonPressedSequenceExecuting) return;
            ButtonEjections.Remove(__instance.Pointer);
            if (_anchorInput == null || _anchorInput.Generation != _generation || _anchorInput.Hands == 0 ||
                !Same(_anchorInput.Anchor.Owner, __instance.grabbableObject) || !__instance.CanManuallyEject ||
                __instance.CurrentMagazine == null || __instance.onReleaseButtonPressedSequence == null) return;
            bool pressed = __instance.releaseButton switch
            {
                Quack.VR.Runtime.Input.GrabbableInputReceiverButton.Trigger => __0.TriggerValue > 0.5f,
                Quack.VR.Runtime.Input.GrabbableInputReceiverButton.Grip => __0.GripValue > 0.5f,
                Quack.VR.Runtime.Input.GrabbableInputReceiverButton.Primary => __0.IsPrimaryButtonPressed,
                Quack.VR.Runtime.Input.GrabbableInputReceiverButton.Secondary => __0.IsSecondaryButtonPressed,
                _ => false
            };
            if (!pressed) return;
            state = new ButtonAction { Port = __instance, Item = __instance.CurrentMagazine, Hands = _anchorInput.Hands, Sequence = __instance.onReleaseButtonPressedSequence };
            if (ButtonEjections.Count >= 64) ButtonEjections.Clear();
            ButtonEjections[__instance.Pointer] = state;
        }); __state = state;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.Quack_VR_Runtime_Interaction_Hands_IGrabbableInputReceiver_ReceiveInput), new[] { typeof(GrabbableInputData) })]
    private static Exception? MagazineButtonFinalizer(MagazinePort __instance, Exception? __exception, ButtonAction? __state)
    {
        Safe(() =>
        {
            if (__state != null && ButtonEjections.TryGetValue(__instance.Pointer, out var current) && ReferenceEquals(current, __state) &&
                (__exception != null || !__instance.isReleaseButtonPressedSequenceExecuting)) ButtonEjections.Remove(__instance.Pointer);
        });
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePortEjectGunAction), nameof(MagazinePortEjectGunAction.Execute), new[] { typeof(GunActionContext) })]
    private static void EjectActionPrefix(MagazinePortEjectGunAction __instance, out EjectActionScope __state)
    { __state = new EjectActionScope { Parent = _ejectAction, Action = __instance }; _ejectAction = __state; }

    [HarmonyFinalizer, HarmonyPatch(typeof(MagazinePortEjectGunAction), nameof(MagazinePortEjectGunAction.Execute), new[] { typeof(GunActionContext) })]
    private static Exception? EjectActionFinalizer(Exception? __exception, EjectActionScope? __state)
    { if (__state != null && ReferenceEquals(_ejectAction, __state)) _ejectAction = __state.Parent; return __exception; }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.HandleLoadableInsertionStarted), new[] { typeof(Magazine) })]
    private static void InsertStartPrefix(MagazinePort __instance, Magazine __0) => Safe(() =>
    {
        if (__0 == null) return;
        int hands = ObjectHands(__0.GrabbableObject);
        if (hands == 0) return;
        if (Insertions.Count >= 64) Insertions.Clear();
        Insertions[__instance.Pointer] = new MagazineAction { Port = __instance, Item = __0, Hands = hands, Name = "MagazineInsert" };
    });

    [HarmonyPostfix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.HandleLoadableInserted), new[] { typeof(Magazine) })]
    private static void InsertCompletePostfix(MagazinePort __instance, Magazine __0) => Safe(() =>
    {
        if (!Insertions.TryGetValue(__instance.Pointer, out var state) || !Valid(state) || !Same(state.Item, __0) ||
            !Same(__instance.CurrentMagazine, __0) || !Same(__0.DockedPort, __instance)) return;
        state.Consumed = true; Insertions.Remove(__instance.Pointer);
        PlayHands(state.Hands, state.Name);
    });

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.HandleLoadableInsertionCancelled), new[] { typeof(Magazine) })]
    private static void InsertCancelPrefix(MagazinePort __instance, Magazine __0) => Safe(() =>
    { if (Insertions.TryGetValue(__instance.Pointer, out var state) && Same(state.Item, __0)) Insertions.Remove(__instance.Pointer); });

    private static void BeginEject(MagazinePort port)
    {
        Local();
        var item = port.CurrentMagazine;
        if (item == null || port.IsLoading || port.IsEjecting) return;
        if (Ejections.TryGetValue(port.Pointer, out var existing) && Valid(existing) && Same(existing.Item, item)) return;
        int hands = ObjectHands(item.GrabbableObject);
        if (hands == 0 && _ejectAction != null && Same(_ejectAction.Action.magazinePort, port) &&
            ButtonEjections.TryGetValue(port.Pointer, out var button) && Valid(button) && Same(button.Item, item) &&
            button.Sequence.IsExecuting && Same(button.Sequence.currentGunAction, _ejectAction.Action))
        {
            hands = button.Hands;
            button.Consumed = true;
            ButtonEjections.Remove(port.Pointer);
        }
        if (hands == 0) return;
        if (Ejections.Count >= 64) Ejections.Clear();
        Ejections[port.Pointer] = new MagazineAction { Port = port, Item = item, Hands = hands, Name = "MagazineEject" };
    }

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.EjectInstant), new Type[] { })]
    private static void EjectInstantPrefix(MagazinePort __instance) => Safe(() => BeginEject(__instance));

    [HarmonyPrefix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.EjectAsync), new Type[] { })]
    private static void EjectAsyncPrefix(MagazinePort __instance) => Safe(() => BeginEject(__instance));

    [HarmonyPrefix, HarmonyPatch(typeof(ZavrMagazinePort), nameof(ZavrMagazinePort.EjectAsync), new Type[] { })]
    private static void ZavrEjectAsyncPrefix(ZavrMagazinePort __instance) => Safe(() => BeginEject(__instance));

    [HarmonyPostfix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.HandleLoadableEjected), new[] { typeof(Magazine) })]
    private static void EjectCompletePostfix(MagazinePort __instance, Magazine __0) => Safe(() =>
    {
        if (!Ejections.TryGetValue(__instance.Pointer, out var state) || !Valid(state) || !Same(state.Item, __0) || __0.DockedPort != null) return;
        // Sync clears CurrentMagazine after this callback; async clears it before the await.
        state.Consumed = true; Ejections.Remove(__instance.Pointer);
        PlayHands(state.Hands, state.Name);
    });

    [HarmonyPostfix, HarmonyPatch(typeof(MagazinePort), nameof(MagazinePort.OnDestroy), new Type[] { })]
    private static void MagazineDestroyPostfix(MagazinePort __instance) => Safe(() => { Insertions.Remove(__instance.Pointer); Ejections.Remove(__instance.Pointer); ButtonEjections.Remove(__instance.Pointer); });
    #endregion

    #region Confirmed ammunition return and map supply collection
    // Integration into InvalidateActions(): AmmoReturnCycles.Clear(); _ammoReturnScope = null;
    // Integration into ClearAmmoStateForObject(item): ClearAmmoReturnForObject(item);
    // Root provides PlayAmmoPouch(bool stored) and bounded TraceInteraction(code,message).
    // A completed return motion to the actual local pouch is sufficient even if
    // reserve capacity rejects more stock. The no-animation fallback needs commit.
    private sealed class AmmoReturnCycle : ActionState
    {
        public ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour Source = null!;
        public PlayerBehaviour Player = null!;
        public PlayerLoadoutManager Loadout = null!;
        public ZombieArmyVR.Player.Data.PlayerAmmoData Data = null!;
        public Quack.Attack.Runtime.DamageSources.Guns.Magazines.ILoadable Payload = null!;
        public GrabbableObject Item = null!;
        public ZombieArmyVR.Gameplay.Weapons.Guns.ZavrGun? Gun;
        public int Amount;
        public bool Committed;
        public bool PhysicalCompleted;
    }
    private sealed class AmmoReturnScope { public AmmoReturnScope? Parent; public AmmoReturnCycle? Cycle; }
    private sealed class AmmoReturnAddState : ActionState
    {
        public AmmoReturnCycle Cycle = null!;
        public int Before;
    }
    private static readonly Dictionary<nint, AmmoReturnCycle> AmmoReturnCycles = new();
    [ThreadStatic] private static AmmoReturnScope? _ammoReturnScope;

    private static bool CurrentAmmoReturn(AmmoReturnCycle? cycle) => Valid(cycle) &&
        AmmoReturnCycles.TryGetValue(cycle!.Source.Pointer, out var current) && ReferenceEquals(current, cycle);

    private static void ClearAmmoReturnForObject(GrabbableObject item)
    {
        foreach (var pair in AmmoReturnCycles.Where(pair => Same(pair.Value.Item, item)).ToArray())
            AmmoReturnCycles.Remove(pair.Key);
    }

    private static bool AmmoReturnIdentity(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour source,
        PlayerBehaviour player, out PlayerLoadoutManager? loadout)
    {
        loadout = null;
        if (!NetworkPlayerService.TryGetLocalPlayerLoadoutManager(out var manager) || manager == null ||
            !manager.IsLoadoutInitialized || manager.loadingMissionLoadout || !Same(manager.PlayerBehaviour, player) ||
            !Same(manager, source.localPlayerLoadoutManager) || source.playerAmmoData == null ||
            !Same(manager.PlayerAmmoData, source.playerAmmoData)) return false;
        // DeinitializedUpdate has a real local no-animation recovery branch. Do not
        // require network initialization for that branch; its local inventory links
        // remain mandatory. Initialized remote return replication is excluded.
        if (source.IsInitialized && (source.Ownership == null || !source.Ownership.IsLocallyOwned)) return false;
        loadout = manager; return true;
    }

    private static bool FinishedAmmoPouchMotion(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour source,
        PlayerLoadoutManager loadout) =>
        source.currentLocalInterpolationMode == ZombieArmyVR.Gameplay.TacticalVest.AbstractReturnToInventoryBehaviour.InterpolationMode.FancySlerp &&
        source.hasFinishedInterpolating && source.hasFinishedLocalSlerp && loadout.AmmoPouch != null &&
        Same(source.destinationTransform, loadout.AmmoPouch.transform);

    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.OnFinishedLocalInterpolation), new Type[] { })]
    private static void AmmoReturnFinishPrefix(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour __instance, out AmmoReturnScope __state)
    {
        var scope = new AmmoReturnScope { Parent = _ammoReturnScope };
        Safe(() =>
        {
            TraceInteraction("ammo-return-entry", "return endpoint reached; checking completed local pouch motion or reserve commit");
            var player = Local();
            if (player == null || !AmmoReturnIdentity(__instance, player, out var loadout) ||
                (__instance.IsInitialized && !__instance.hasFinishedInterpolating) || __instance.grabbableObject == null ||
                __instance.grabbableObject.IsGrabbed || __instance.IsBusy() || __instance.loadable == null ||
                !Same(__instance.loadable.GrabbableObject, __instance.grabbableObject) || !__instance.HasAmmunitionRemaining())
            { TraceInteraction("ammo-return-reject", "endpoint rejected: local identity, completed motion, payload or busy state"); return; }
            var payload = __instance.loadable;
            var gun = payload.ParentGun?.TryCast<ZombieArmyVR.Gameplay.Weapons.Guns.ZavrGun>();
            int amount = __instance.GetAmmoAmount();
            bool physical = FinishedAmmoPouchMotion(__instance, loadout!);
            if (amount <= 0 || (!physical && gun == null))
            { TraceInteraction("ammo-return-reject", "endpoint has no recoverable ammunition or verifiable return route"); return; }
            if (AmmoReturnCycles.TryGetValue(__instance.Pointer, out var previous) &&
                previous.Generation == _generation && Same(previous.Payload, payload) && Same(previous.Item, __instance.grabbableObject))
            {
                if (!previous.Consumed) scope.Cycle = previous; // nested same endpoint shares one action
                return;
            }
            if (AmmoReturnCycles.Count >= 128) AmmoReturnCycles.Remove(AmmoReturnCycles.Keys.First());
            var cycle = new AmmoReturnCycle { Source = __instance, Player = player, Loadout = loadout!,
                Data = __instance.playerAmmoData!, Payload = payload, Item = __instance.grabbableObject, Gun = gun, Amount = amount, PhysicalCompleted = physical };
            AmmoReturnCycles[__instance.Pointer] = cycle; scope.Cycle = cycle;
        });
        // A rejected inner endpoint must not borrow an outer endpoint's inventory scope.
        scope.Parent = _ammoReturnScope; _ammoReturnScope = scope; __state = scope;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Player.Data.PlayerAmmoData), nameof(ZombieArmyVR.Player.Data.PlayerAmmoData.TryAddAmmo), new[] { typeof(int), typeof(ZombieArmyVR.Gameplay.Weapons.Guns.ZavrGun) })]
    private static void AmmoReturnAddPrefix(ZombieArmyVR.Player.Data.PlayerAmmoData __instance, int __0,
        ZombieArmyVR.Gameplay.Weapons.Guns.ZavrGun __1, out AmmoReturnAddState? __state)
    {
        AmmoReturnAddState? state = null;
        Safe(() =>
        {
            var player = Local(); var cycle = _ammoReturnScope?.Cycle;
            if (player == null || !CurrentAmmoReturn(cycle) || !Same(player, cycle!.Player) ||
                !Same(__instance, cycle.Data) || !Same(__1, cycle.Gun) || __0 != cycle.Amount || __0 <= 0 ||
                !AmmoReturnIdentity(cycle.Source, player, out var currentLoadout) || !Same(currentLoadout, cycle.Loadout) ||
                !Same(cycle.Source.playerAmmoData, cycle.Data) || !Same(cycle.Source.loadable, cycle.Payload) ||
                !Same(cycle.Source.grabbableObject, cycle.Item) || cycle.Item.IsGrabbed) return;
            state = new AmmoReturnAddState { Cycle = cycle, Before = __instance.GetReserveAmmoCount(__1) };
        }); __state = state;
    }
    [HarmonyPostfix, HarmonyPatch(typeof(ZombieArmyVR.Player.Data.PlayerAmmoData), nameof(ZombieArmyVR.Player.Data.PlayerAmmoData.TryAddAmmo), new[] { typeof(int), typeof(ZombieArmyVR.Gameplay.Weapons.Guns.ZavrGun) })]
    private static void AmmoReturnAddPostfix(bool __result, AmmoReturnAddState? __state) => Safe(() =>
    {
        if (!__result || !Valid(__state)) return;
        var player = Local(); var cycle = __state!.Cycle;
        if (!Valid(__state) || player == null || !CurrentAmmoReturn(cycle) ||
            !Same(player, cycle.Player) || !AmmoReturnIdentity(cycle.Source, player, out var currentLoadout) ||
            !Same(currentLoadout, cycle.Loadout) || !Same(cycle.Source.playerAmmoData, cycle.Data) ||
            !Same(cycle.Source.loadable, cycle.Payload) || !Same(cycle.Source.grabbableObject, cycle.Item) ||
            cycle.Gun == null || cycle.Data.GetReserveAmmoCount(cycle.Gun) <= __state.Before) return;
        __state.Consumed = true; cycle.Committed = true;
        TraceInteraction("ammo-return-commit", "native TryAddAmmo succeeded and matching reserve count increased");
    });

    [HarmonyPostfix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.OnFinishedLocalInterpolation), new Type[] { })]
    private static void AmmoReturnFinishPostfix(AmmoReturnScope? __state) => Safe(() =>
    {
        var player = Local(); var cycle = __state?.Cycle;
        if (player == null || !CurrentAmmoReturn(cycle) || !Same(player, cycle!.Player) ||
            !AmmoReturnIdentity(cycle.Source, player, out var currentLoadout) || !Same(currentLoadout, cycle.Loadout) ||
            !Same(cycle.Source.playerAmmoData, cycle.Data) || !Same(cycle.Payload, cycle.Source.loadable) ||
            !Same(cycle.Item, cycle.Source.grabbableObject) || cycle.Item.IsGrabbed || cycle.Source.IsBusy()) return;
        cycle.Consumed = true;
        bool physical = cycle.PhysicalCompleted && FinishedAmmoPouchMotion(cycle.Source, cycle.Loadout);
        if (!physical && !cycle.Committed) { TraceInteraction("ammo-return-reject", "no completed pouch motion or inventory commit"); return; }
        TraceInteraction("ammo-return-confirmed", physical ? "completed movement to the actual local pouch" : "no-animation return committed reserve inventory");
        PlayAmmoPouch(true); // right abdomen/chest body routing supplied by the parent task; no invented hand
    });
    [HarmonyFinalizer, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.OnFinishedLocalInterpolation), new Type[] { })]
    private static Exception? AmmoReturnFinishFinalizer(Exception? __exception, AmmoReturnScope? __state)
    {
        Safe(() => { if (__exception != null && __state?.Cycle != null) __state.Cycle.Consumed = true; });
        if (__state != null && ReferenceEquals(_ammoReturnScope, __state)) _ammoReturnScope = __state.Parent;
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.StartLocalInterpolation), new Type[] { })]
    private static void AmmoReturnStartPrefix(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour __instance) => Safe(() => AmmoReturnCycles.Remove(__instance.Pointer));
    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.ResetInterpolationValues), new Type[] { })]
    private static void AmmoReturnResetPrefix(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour __instance) => Safe(() => AmmoReturnCycles.Remove(__instance.Pointer));
    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.HandleReleasedToPool), new[] { typeof(MonoBehaviour) })]
    private static void AmmoReturnPoolPrefix(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour __instance) => Safe(() => AmmoReturnCycles.Remove(__instance.Pointer));
    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour.OnDestroy), new Type[] { })]
    private static void AmmoReturnDestroyPrefix(ZombieArmyVR.Gameplay.Weapons.Ammo.AmmoReturnToInventoryBehaviour __instance) => Safe(() => AmmoReturnCycles.Remove(__instance.Pointer));

    #endregion

    #region Loose ammunition, clips, manual bolt movement and chamber clearing
    private static void ClearAmmoStateForObject(GrabbableObject item)
    {
        ClearAmmoReturnForObject(item);
        LoadingHands.Remove(item.Pointer);
        foreach (var pair in DirectInsertions.Where(pair => Same(pair.Value.Item.GrabbableObject, item)).ToArray())
            DirectInsertions.Remove(pair.Key);
    }

    private static bool PayloadIsLoading(Il2CppObjectBase payload)
    {
        var round = payload.TryCast<LoadableAmmunition>();
        if (round != null) return round.IsBeingLoaded;
        var clip = payload.TryCast<AmmunitionClip>();
        return clip != null && clip.IsBeingLoaded;
    }

    // The loader's real start sets IsBeingLoaded, then releases the item before
    // invoking its completion callback. Capture the hand at that exact release.
    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.ReleaseAllGrabbingHands), new[] { typeof(ReleaseContext) })]
    private static void LoadingReleasePrefix(GrabbableObject __instance) => Safe(() =>
    {
        LoadingHands.Remove(__instance.Pointer);
        Il2CppObjectBase? payload = null; Gun? gun = null;
        var round = __instance.GetComponentInParent<LoadableAmmunition>();
        if (round != null && Same(round.GrabbableObject, __instance) && round.IsBeingLoaded) { payload = round; gun = round.ParentGun; }
        else
        {
            var clip = __instance.GetComponentInParent<AmmunitionClip>();
            if (clip != null && Same(clip.GrabbableObject, __instance) && clip.IsBeingLoaded) { payload = clip; gun = clip.ParentGun; }
        }
        if (payload == null) return;
        int hands = FiringHands(__instance);
        if (hands == 0) return;
        if (LoadingHands.Count >= 128) LoadingHands.Remove(LoadingHands.Keys.First());
        LoadingHands[__instance.Pointer] = new LoadingHand { Item = __instance, Payload = payload, Gun = gun, Hands = hands };
    });

    // The game's cancellation closure clears IsBeingLoaded before restoring the
    // anchors. Normal insertion completion does not pass this restoration point.
    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.SetAnchorsVisibleToSensor), new[] { typeof(bool) })]
    private static void LoadingSensorRestoredPrefix(GrabbableObject __instance, bool __0) => Safe(() =>
    {
        if (!__0) return;
        if (LoadingHands.TryGetValue(__instance.Pointer, out var state) && !PayloadIsLoading(state.Payload)) ClearAmmoStateForObject(__instance);
        foreach (var pair in DirectInsertions.Where(pair => Same(pair.Value.Item.GrabbableObject, __instance) && !pair.Value.Item.IsBeingLoaded).ToArray())
            DirectInsertions.Remove(pair.Key);
    });

    private static int LoadingItemHands(Il2CppObjectBase payload, GrabbableObject? item, Gun? gun)
    {
        if (Local() == null || item == null) return 0;
        int current = FiringHands(item);
        if (current != 0) return current;
        if (!LoadingHands.TryGetValue(item.Pointer, out var state) || !Valid(state) || !Same(state.Payload, payload) || !Same(state.Item, item)) return 0;
        return Same(state.Gun, gun) || (state.Gun == null && gun == null) ? state.Hands : 0;
    }

    private static AmmoLoadState? CaptureAmmoLoad(Il2CppObjectBase payload, GrabbableObject? item, Gun? gun, AbstractAmmunitionProvider? magazine, string name, AmmunitionClip? clip = null)
    {
        if (item == null || magazine == null) return null;
        int hands = LoadingItemHands(payload, item, gun);
        return hands == 0 ? null : new AmmoLoadState { Item = item, Payload = payload, Magazine = magazine, Hands = hands,
            BeforeCount = magazine.CurrentAmmunitionCount, Name = name, Clip = clip };
    }

    private static void CompleteAmmoLoad(AmmoLoadState? state, bool clipAccepted = true)
    {
        if (Local() == null || !Valid(state)) return;
        if (LoadingHands.TryGetValue(state!.Item.Pointer, out var pending) && Same(pending.Payload, state.Payload)) LoadingHands.Remove(state.Item.Pointer);
        if (!clipAccepted || state.Magazine.CurrentAmmunitionCount <= state.BeforeCount) return;
        state.Consumed = true;
        PlayHands(state.Hands, state.Name);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AmmunitionMagazineLoader), nameof(AmmunitionMagazineLoader.HandleLoadableInserted), new[] { typeof(LoadableAmmunition) })]
    private static void LooseInsertPrefix(AmmunitionMagazineLoader __instance, LoadableAmmunition __0, out AmmoLoadState? __state)
    { AmmoLoadState? state = null; Safe(() => state = CaptureAmmoLoad(__0, __0.GrabbableObject, __0.ParentGun, __instance.magazine, "BulletInsert")); __state = state; }

    [HarmonyPostfix, HarmonyPatch(typeof(AmmunitionMagazineLoader), nameof(AmmunitionMagazineLoader.HandleLoadableInserted), new[] { typeof(LoadableAmmunition) })]
    private static void LooseInsertPostfix(AmmoLoadState? __state) => Safe(() => CompleteAmmoLoad(__state));

    [HarmonyPrefix, HarmonyPatch(typeof(NetworkAmmunitionMagazineLoader), nameof(NetworkAmmunitionMagazineLoader.HandleLoadableInserted), new[] { typeof(LoadableAmmunition) })]
    private static void NetworkLooseInsertPrefix(NetworkAmmunitionMagazineLoader __instance, LoadableAmmunition __0, out AmmoLoadState? __state)
    { AmmoLoadState? state = null; Safe(() => state = CaptureAmmoLoad(__0, __0.GrabbableObject, __0.ParentGun, __instance.magazine, "BulletInsert")); __state = state; }

    [HarmonyPostfix, HarmonyPatch(typeof(NetworkAmmunitionMagazineLoader), nameof(NetworkAmmunitionMagazineLoader.HandleLoadableInserted), new[] { typeof(LoadableAmmunition) })]
    private static void NetworkLooseInsertPostfix(AmmoLoadState? __state) => Safe(() => CompleteAmmoLoad(__state));

    [HarmonyPrefix, HarmonyPatch(typeof(AmmunitionClipMagazineLoader), nameof(AmmunitionClipMagazineLoader.HandleLoadableInserted), new[] { typeof(AmmunitionClip) })]
    private static void ClipInsertPrefix(AmmunitionClipMagazineLoader __instance, AmmunitionClip __0, out AmmoLoadState? __state)
    { AmmoLoadState? state = null; Safe(() => state = CaptureAmmoLoad(__0, __0.GrabbableObject, __0.ParentGun, __instance.magazine, "ClipInsert", __0)); __state = state; }

    [HarmonyPostfix, HarmonyPatch(typeof(AmmunitionClipMagazineLoader), nameof(AmmunitionClipMagazineLoader.HandleLoadableInserted), new[] { typeof(AmmunitionClip) })]
    private static void ClipInsertPostfix(AmmunitionClipMagazineLoader __instance, AmmoLoadState? __state) => Safe(() =>
        CompleteAmmoLoad(__state, __state?.Clip != null && __state.Clip.IsInserted && Same(__instance.currentClip, __state.Clip)));

    private static bool IsLoaderChamber(DirectChamberLoader loader, Chamber chamber)
    {
        var chambers = loader.Chambers;
        if (chambers == null) return false;
        for (int i = 0; i < chambers.Length; i++) if (Same(chambers[i], chamber)) return true;
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(DirectChamberLoader), nameof(DirectChamberLoader.HandleLoadableInsertionStarted), new[] { typeof(LoadableAmmunition) })]
    private static void DirectInsertStartPrefix(DirectChamberLoader __instance, LoadableAmmunition __0) => Safe(() =>
    {
        if (__0 != null)
            foreach (var pair in DirectInsertions.Where(pair => Same(pair.Value.Item, __0)).ToArray()) DirectInsertions.Remove(pair.Key);
        if (__0 == null || __0.GrabbableObject == null || __0.HeldChamber == null || !IsLoaderChamber(__instance, __0.HeldChamber)) return;
        int hands = FiringHands(__0.GrabbableObject);
        if (hands == 0 || Same(__0.HeldChamber.HeldAmmunition, __0)) return;
        if (DirectInsertions.Count >= 128) DirectInsertions.Remove(DirectInsertions.Keys.First());
        DirectInsertions[(__instance.Pointer, __0.Pointer)] = new DirectLoadState { Loader = __instance, Item = __0, Chamber = __0.HeldChamber,
            Before = __0.HeldChamber.HeldAmmunition, Hands = hands };
    });

    [HarmonyPostfix, HarmonyPatch(typeof(DirectChamberLoader), nameof(DirectChamberLoader.HandleLoadableInserted), new[] { typeof(LoadableAmmunition) })]
    private static void DirectInsertCompletePostfix(DirectChamberLoader __instance, LoadableAmmunition __0) => Safe(() =>
    {
        if (Local() == null || !DirectInsertions.TryGetValue((__instance.Pointer, __0.Pointer), out var state) || !Valid(state) || !Same(state.Item, __0) || !IsLoaderChamber(__instance, state.Chamber) ||
            Same(state.Before, __0) || !Same(state.Chamber.HeldAmmunition, __0) || !Same(__0.HeldChamber, state.Chamber)) return;
        state.Consumed = true; DirectInsertions.Remove((__instance.Pointer, __0.Pointer));
        if (__0.GrabbableObject != null) LoadingHands.Remove(__0.GrabbableObject.Pointer);
        PlayHands(state.Hands, "BulletInsert");
    });

    // IL2CPP inlines the threshold wrappers into these LateUpdate bodies.
    // Keep one physical grip per local hand. A release only authorizes the
    // original components to finish a native spring return.
    private static bool HasBoltReturn =>
        BoltGrips[0]?.ReleasedAt != null || BoltGrips[1]?.ReleasedAt != null;

    private static void MarkBoltReleased(ReleaseEvent release)
    {
        for (int i = 0; i < BoltGrips.Length; i++)
        {
            var grip = BoltGrips[i];
            if (!Valid(grip) || !Same(grip!.Hand, release.Hand) ||
                !Same(grip.Item, release.Object) || !Same(grip.Anchor, release.Anchor)) continue;
            var context = release.ReleaseContext;
            if (context != null && (context.ReleasedToGrabSlot || context.Invoker is
                ReleaseContext.InvokerType.HandTransfer or ReleaseContext.InvokerType.GrabSlotAttach or
                ReleaseContext.InvokerType.ConflictResolution))
            {
                BoltGrips[i] = null;
                continue;
            }
            grip.ReleasedAt ??= Environment.TickCount64;
        }
    }

    private static void CancelBoltReturn(Chamber chamber)
    {
        if (!HasBoltReturn) return;
        for (int i = 0; i < BoltGrips.Length; i++)
        {
            var grip = BoltGrips[i];
            if (grip?.ReleasedAt == null) continue;
            foreach (var part in grip.Parts.Values)
            {
                if (!Same(part.Chamber, chamber)) continue;
                BoltGrips[i] = null;
                break;
            }
        }
    }

    private static GrabbableObject? BoltWeapon(Il2CppObjectBase source) => source switch
    {
        BasicBoltBehaviour bolt => bolt.gun?.GrabbableObject,
        OpenBoltSlideBehaviour bolt => bolt.gun?.GrabbableObject,
        SequentialBoltMovementBehaviour bolt => bolt.gunGrabbableObject,
        GreaseGunBoltBehaviour bolt => bolt.gun?.GrabbableObject,
        LockableGunSlideBehaviour slide => slide.gun?.GrabbableObject,
        PumpActionBehaviour pump => pump.gun?.GrabbableObject,
        _ => null
    };

    private static bool HoldsBoltWeapon(GrabbyHand? hand, GrabbableObject weapon, GrabAnchor operatedAnchor)
    {
        if (hand == null || !Same(hand.CurrentlyGrabbedObject, weapon)) return false;
        var anchor = hand.CurrentlyGrabbedAnchor;
        return anchor != null && !Same(anchor, operatedAnchor) && anchor.IsGrabbed &&
            Same(anchor.Owner, weapon) && Same(anchor.GrabbingHand, hand);
    }

    private static int BoltWeaponHands(PlayerBehaviour player, BoltPart part, GrabAnchor operatedAnchor)
    {
        var weapon = part.Weapon;
        if (weapon == null || !Same(weapon, BoltWeapon(part.Source))) return 0;
        int hands = HoldsBoltWeapon(player.LeftGrabbyHand, weapon, operatedAnchor) ? 1 : 0;
        if (HoldsBoltWeapon(player.RightGrabbyHand, weapon, operatedAnchor)) hands |= 2;
        return hands;
    }

    private static BoltState? BeginBoltFrame(Il2CppObjectBase source, GrabAnchor? anchor, bool nativeSpring)
    {
        int hands = 0;
        var hand = anchor?.GrabbingHand;
        var item = anchor?.Owner;
        if (anchor != null && anchor.IsGrabbed && hand != null && Same(hand.CurrentlyGrabbedObject, item))
            hands = LocalHand(hand);
        if (anchor != null)
            TraceInteraction(hands == 0 ? "bolt-grip-unverified" : "bolt-held-frame",
                hands == 0 ? "bolt frame has no verified local operating hand" : "captured the local bolt grip before native movement");
        if (hands != 0)
        {
            int slot = hands - 1;
            var grip = BoltGrips[slot];
            if (!Valid(grip) || grip!.ReleasedAt != null || !Same(grip.Item, item) ||
                !Same(grip.Anchor, anchor) || !Same(grip.Hand, hand))
                BoltGrips[slot] = grip = new BoltGrip { Hands = hands, Item = item!, Anchor = anchor!, Hand = hand! };
            if (!grip.Parts.TryGetValue(source.Pointer, out var part))
            {
                if (grip.Parts.Count >= 8) grip.Parts.Clear();
                grip.Parts[source.Pointer] = part = new BoltPart { Source = source };
            }
            part.Weapon ??= BoltWeapon(source);
            return _bolt = new BoltState { Parent = _bolt, Hands = hands, Grip = grip, Part = part };
        }

        for (int i = 0; HasBoltReturn && i < BoltGrips.Length; i++)
        {
            var grip = BoltGrips[i];
            if (grip?.ReleasedAt is not long releasedAt) continue;
            // The limit only expires provenance. The native edge determines playback.
            if (Environment.TickCount64 - releasedAt > 2000)
            {
                BoltGrips[i] = null;
                continue;
            }
            if (!Valid(grip) || !grip.Parts.TryGetValue(source.Pointer, out var part) || !Same(part.Source, source)) continue;
            if (!nativeSpring || grip.LastStroke == BoltStroke.Push)
            {
                grip.Parts.Remove(source.Pointer);
                if (grip.Parts.Count == 0) BoltGrips[i] = null;
                continue;
            }
            if (part.ReturnArmed && Local() != null && ReferenceEquals(BoltGrips[i], grip))
                return _bolt = new BoltState { Parent = _bolt, Hands = grip.Hands, Grip = grip, Part = part, Returning = true };
        }
        return _bolt == null ? null : _bolt = new BoltState { Parent = _bolt };
    }

    private static void CaptureBoltChamber(BoltState state, Chamber? chamber)
    {
        state.Chamber = chamber;
        if (state.Part != null) state.Part.Chamber = chamber;
        state.BeforeAmmo = chamber?.HeldAmmunition;
    }

    private static void CaptureSimpleBolt(BoltState state, Chamber? chamber, ThresholdGunActionSequences? threshold, Vector3Restriction? travel)
    {
        CaptureBoltChamber(state, chamber);
        state.Threshold = threshold;
        state.BeforePull = state.BeforePush = threshold?.IsTriggered ?? false;
        state.Travel = travel;
        CaptureBoltTravel(state, threshold?.ResetThreshold ?? float.NaN);
    }

    private static float BoltTravel(BoltState state) =>
        state.Travel?.OverallDelta ?? state.SequentialTravel?.stage1Progress ?? float.NaN;

    private static void CaptureBoltTravel(BoltState state, float reset)
    {
        state.ResetTravel = reset;
        state.BeforeTravel = BoltTravel(state);
        if (state.Returning && !Same(state.Part?.ReturnThreshold, BoltResetThreshold(state)))
        {
            state.Part!.ReturnArmed = false;
            state.Hands = 0;
        }
    }

    private static Il2CppObjectBase? BoltResetThreshold(BoltState state) =>
        (Il2CppObjectBase?)state.Threshold ?? (Il2CppObjectBase?)state.SlideThreshold ?? state.PushThreshold;

    private static Il2CppObjectBase? BoltMotionSource(BoltState state) =>
        (Il2CppObjectBase?)state.Travel ?? state.SequentialTravel;

    private static void RejectBoltFrame(ref BoltState? state, Exception error)
    {
        if (state == null && _bolt != null)
            state = _bolt = new BoltState { Parent = _bolt };
        if (state != null) state.Hands = 0;
        LogPatchError(error);
    }

    private static void CompleteBolt(BoltState? state)
    {
        if (state is not { Hands: > 0, Grip: { } grip, Part: { } part }) return;
        var player = Local();
        if (player == null || !Valid(state) || !ReferenceEquals(BoltGrips[state.Hands - 1], grip)) return;
        bool? singleThreshold = state.Threshold?.IsTriggered ?? state.SlideThreshold?.isTriggered;
        bool? pushTriggered = singleThreshold ?? state.PushThreshold?.isTriggered;
        bool pull = !state.Returning && !state.BeforePull && (singleThreshold ?? state.PullThreshold?.isTriggered) == true;
        bool push = state.BeforePush && pushTriggered == false;
        bool wasArmed = part.ReturnArmed;
        var resetThreshold = BoltResetThreshold(state);
        var motionSource = BoltMotionSource(state);
        float travel = BoltTravel(state);
        bool hasTravel = resetThreshold != null && float.IsFinite(travel) &&
            float.IsFinite(state.BeforeTravel) && float.IsFinite(state.ResetTravel);
        bool crossedReset = hasTravel && state.BeforeTravel > state.ResetTravel && travel <= state.ResetTravel;
        if (!state.Returning)
        {
            if (hasTravel && travel > state.BeforeTravel && travel > state.ResetTravel)
            {
                part.MovedPastReset = resetThreshold;
                part.MotionSource = motionSource;
            }
            part.ReturnThreshold = resetThreshold;
            part.ReturnArmed = pushTriggered == true ||
                (hasTravel && travel > state.ResetTravel && Same(part.MovedPastReset, resetThreshold) &&
                 Same(part.MotionSource, motionSource));
        }
        else if (hasTravel && Same(part.MovedPastReset, resetThreshold) &&
            Same(part.MotionSource, motionSource) &&
            crossedReset)
        {
            push = true;
        }
        if (state.SequentialTravel != null)
        {
            // Native threshold callbacks read the previous sample, then LateUpdate writes the new one.
            // Stage1 can already be reset when a refilled bolt is grabbed, so also accept real closing travel.
            // A cached latch from an earlier grip cannot confirm movement by this grip.
            push = state.SequentialHasRound && (crossedReset || (push && wasArmed));
            if (!state.Returning)
                part.ReturnArmed = state.SequentialHasRound &&
                    (pushTriggered == true || (hasTravel && travel > state.ResetTravel));
        }
        if (!pull && !push)
        {
            if (state.EjectedHands != 0)
            {
                state.Consumed = true;
                PlayHands(state.EjectedHands, "BulletEject");
            }
            return;
        }
        state.Consumed = true;
        var stroke = pull ? BoltStroke.Pull : BoltStroke.Push;
        if (grip.LastStroke == stroke)
        {
            if (_traceInteractions?.Value == true)
                TraceInteraction("bolt-duplicate", $"{part.Source.GetType().Name} repeated {stroke} in the same grip");
            return;
        }
        grip.LastStroke = stroke;
        if (push)
        {
            part.ReturnArmed = false;
            part.MovedPastReset = null;
            if (state.Returning)
                TraceInteraction("bolt-spring-return", "confirmed native return from the released local grip");
        }
        if (state.Chamber != null)
        {
            if (push) ManualEjections.Remove(state.Chamber.Pointer);
            if (pull && state.BeforeAmmo != null && Same(state.Chamber.HeldAmmunition, state.BeforeAmmo))
            {
                if (ManualEjections.Count >= 128) ManualEjections.Remove(ManualEjections.Keys.First());
                ManualEjections[state.Chamber.Pointer] = new ManualEject { Chamber = state.Chamber, Ammo = state.BeforeAmmo, Hands = state.Hands };
            }
        }
        int recipients = BoltWeaponHands(player, part, grip.Anchor);
        if (_traceInteractions?.Value == true)
            TraceInteraction("bolt-stroke", $"{part.Source.GetType().Name} confirmed {stroke}; operating hand={state.Hands}, weapon holders={recipients}");
        PlayHands(recipients, pull ? "BoltPull" : "BoltPush");
    }

    private static void FinishBoltFrame(BoltState? state)
    {
        if (state is not { Hands: > 0 }) return;
        try { CompleteBolt(state); }
        catch (Exception error) { LogPatchError(error); }
    }

    private static Exception? CloseBoltFrame(Exception? error, BoltState? state)
    {
        if (state != null && ReferenceEquals(_bolt, state)) _bolt = state.Parent;
        return error;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(BasicBoltBehaviour), nameof(BasicBoltBehaviour.LateUpdate), new Type[] { })]
    private static void BasicBoltPrefix(BasicBoltBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            bool held = __instance.isGrabbed;
            __state = BeginBoltFrame(__instance, held ? __instance.boltGrabAnchor : null,
                !held && HasBoltReturn && __instance.useSpring && __instance.isSpringActive);
            if (__state is { Hands: > 0 })
                CaptureSimpleBolt(__state, __instance.chamber, __instance.thresholdSettings, __instance.positionRestriction);
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(BasicBoltBehaviour), nameof(BasicBoltBehaviour.LateUpdate), new Type[] { })]
    private static void BasicBoltPostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(BasicBoltBehaviour), nameof(BasicBoltBehaviour.LateUpdate), new Type[] { })]
    private static Exception? BasicBoltFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(OpenBoltSlideBehaviour), nameof(OpenBoltSlideBehaviour.LateUpdate), new Type[] { })]
    private static void OpenBoltPrefix(OpenBoltSlideBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            bool held = __instance.isGrabbed;
            __state = BeginBoltFrame(__instance, held ? __instance.boltGrabAnchor : null,
                !held && HasBoltReturn && __instance.isSpringActive &&
                !__instance.isTriggerSequenceExecuting && !__instance.isFiringSequenceExecuting);
            if (__state is { Hands: > 0 })
            {
                bool locked = __instance.IsBoltLocked;
                var threshold = locked
                    ? __instance.lockedSequencesThresholdSettings
                    : __instance.unlockedSequencesThresholdSettings;
                CaptureSimpleBolt(__state, __instance.chamber, threshold,
                    locked ? __instance.lockedPositionRestriction : __instance.unlockedPositionRestriction);
            }
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(OpenBoltSlideBehaviour), nameof(OpenBoltSlideBehaviour.LateUpdate), new Type[] { })]
    private static void OpenBoltPostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(OpenBoltSlideBehaviour), nameof(OpenBoltSlideBehaviour.LateUpdate), new Type[] { })]
    private static Exception? OpenBoltFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(SequentialBoltMovementBehaviour), nameof(SequentialBoltMovementBehaviour.LateUpdate), new Type[] { })]
    private static void SequentialBoltPrefix(SequentialBoltMovementBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            bool held = __instance.isGrabbed;
            __state = BeginBoltFrame(__instance, held ? __instance.boltGrabAnchor : null,
                !held && HasBoltReturn && __instance.springSetting?.IsActive == true);
            if (__state is not { Hands: > 0 } state) return;
            var setting = __instance.restrictionSetting;
            if (setting == null || __instance.springSetting?.IsLocked != false)
            {
                // Empty-magazine lock permits some movement but it cannot complete the normal cycle.
                state.Part!.ReturnArmed = false;
                state.Part.MovedPastReset = null;
                state.Hands = 0;
                return;
            }
            CaptureBoltChamber(state, __instance.chamber);
            state.PullThreshold = setting.Stage2Thresholds;
            state.PushThreshold = setting.Stage1Thresholds;
            state.BeforePull = state.PullThreshold?.isTriggered ?? false; state.BeforePush = state.PushThreshold?.isTriggered ?? false;
            state.SequentialTravel = __instance;
            // Snapshot before native feeding can move the last round out of the magazine.
            state.SequentialHasRound = __instance.internalMagazine?.CurrentAmmunitionCount > 0 ||
                state.BeforeAmmo?.IsExpended == false;
            CaptureBoltTravel(state, state.PushThreshold?.ResetThreshold ?? float.NaN);
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(SequentialBoltMovementBehaviour), nameof(SequentialBoltMovementBehaviour.LateUpdate), new Type[] { })]
    private static void SequentialBoltPostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(SequentialBoltMovementBehaviour), nameof(SequentialBoltMovementBehaviour.LateUpdate), new Type[] { })]
    private static Exception? SequentialBoltFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(GreaseGunBoltBehaviour), nameof(GreaseGunBoltBehaviour.UpdateAnimationValues), new Type[] { })]
    private static void GreaseBoltPrefix(GreaseGunBoltBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            bool held = __instance.isGrabbed;
            __state = BeginBoltFrame(__instance, held ? __instance.leverGrabAnchor : null,
                !held && HasBoltReturn && __instance.isSpringActive &&
                !__instance.isTriggerSequenceExecuting && !__instance.isFiringSequenceExecuting);
            if (__state is { Hands: > 0 })
                CaptureSimpleBolt(__state, __instance.chamber, __instance.thresholdSettings, __instance.leverPositionRestriction);
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(GreaseGunBoltBehaviour), nameof(GreaseGunBoltBehaviour.UpdateAnimationValues), new Type[] { })]
    private static void GreaseBoltPostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(GreaseGunBoltBehaviour), nameof(GreaseGunBoltBehaviour.UpdateAnimationValues), new Type[] { })]
    private static Exception? GreaseBoltFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    private static GrabAnchor? SlideGrip(GrabbyHand? hand, GrabbableObject item, Transform followTarget)
    {
        if (hand == null || !Same(hand.CurrentlyGrabbedObject, item) ||
            !Same(hand.TransformTracker?.DefaultFollowTarget, followTarget)) return null;
        var anchor = hand.CurrentlyGrabbedAnchor;
        return anchor != null && anchor.IsGrabbed && Same(anchor.Owner, item) && Same(anchor.GrabbingHand, hand)
            ? anchor : null;
    }

    private static GrabAnchor? FindSlideGrip(LockableGunSlideBehaviour slide)
    {
        var item = slide.grabbableObject;
        var followTarget = slide.followTransform;
        var player = Local();
        if (item == null || followTarget == null || player == null) return null;
        // The slide's native GrabStarted binds followTransform to its operating hand.
        var left = SlideGrip(player.LeftGrabbyHand, item, followTarget);
        var right = SlideGrip(player.RightGrabbyHand, item, followTarget);
        if (left != null && right != null) return null;
        return left ?? right;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(LockableGunSlideBehaviour), nameof(LockableGunSlideBehaviour.LateUpdate), new Type[] { })]
    private static void LockableSlidePrefix(LockableGunSlideBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            bool held = __instance.isGrabbed;
            __state = BeginBoltFrame(__instance, held ? FindSlideGrip(__instance) : null,
                !held && HasBoltReturn && __instance.isSpringActive);
            if (__state is { Hands: > 0 } state)
            {
                CaptureBoltChamber(state, __instance.chamber);
                bool locked = __instance.isLocked;
                state.SlideThreshold = locked
                    ? __instance.lockedThresholdSettings : __instance.unlockedThresholdSettings;
                state.BeforePull = state.BeforePush = state.SlideThreshold?.isTriggered ?? false;
                state.Travel = locked ? __instance.lockedPositionRestriction : __instance.unlockedPositionRestriction;
                CaptureBoltTravel(state, state.SlideThreshold?.ResetThreshold ?? float.NaN);
            }
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(LockableGunSlideBehaviour), nameof(LockableGunSlideBehaviour.LateUpdate), new Type[] { })]
    private static void LockableSlidePostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(LockableGunSlideBehaviour), nameof(LockableGunSlideBehaviour.LateUpdate), new Type[] { })]
    private static Exception? LockableSlideFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(PumpActionBehaviour), nameof(PumpActionBehaviour.LateUpdate), new Type[] { })]
    private static void PumpBoltPrefix(PumpActionBehaviour __instance, out BoltState? __state)
    {
        __state = null;
        try
        {
            GrabAnchor? anchor = null;
            if (!__instance.isGamePaused && __instance.isMovementEnabled && !__instance.isAutoReloadEnabled)
            {
                var pumpAnchor = __instance.pumpGrabAnchor;
                if (pumpAnchor != null && Same(pumpAnchor.GrabbingHand, __instance.pumpGrabbyHand))
                    anchor = pumpAnchor;
            }
            __state = BeginBoltFrame(__instance, anchor, false);
            if (__state is { Hands: > 0 })
                CaptureSimpleBolt(__state, __instance.chamber, __instance.thresholdSettings, __instance.positionRestriction);
        }
        catch (Exception error) { RejectBoltFrame(ref __state, error); }
    }
    [HarmonyPostfix, HarmonyPatch(typeof(PumpActionBehaviour), nameof(PumpActionBehaviour.LateUpdate), new Type[] { })]
    private static void PumpBoltPostfix(BoltState? __state) => FinishBoltFrame(__state);
    [HarmonyFinalizer, HarmonyPatch(typeof(PumpActionBehaviour), nameof(PumpActionBehaviour.LateUpdate), new Type[] { })]
    private static Exception? PumpBoltFinalizer(Exception? __exception, BoltState? __state)
        => CloseBoltFrame(__exception, __state);

    [HarmonyPrefix, HarmonyPatch(typeof(Chamber), nameof(Chamber.SetCurrentAmmunition), new[] { typeof(Ammunition) })]
    private static void ChamberSetPrefix(Chamber __instance) => Safe(() => ManualEjections.Remove(__instance.Pointer));

    [HarmonyPrefix, HarmonyPatch(typeof(Chamber), nameof(Chamber.TryClearChamber), new[] { typeof(Ammunition) }, new[] { ArgumentType.Out })]
    private static void ChamberClearPrefix(Chamber __instance, out ClearState? __state)
    {
        ClearState? state = null;
        Safe(() =>
        {
            if (Local() == null || _firingDepth > 0 || __instance.HeldAmmunition == null) return;
            var ammo = __instance.HeldAmmunition;
            int hands = ammo.TryCast<LoadableAmmunition>() is { } round ? FiringHands(round.GrabbableObject) : 0;
            ManualEjections.TryGetValue(__instance.Pointer, out var pending);
            if (pending != null && (!Valid(pending) || !Same(pending.Ammo, ammo))) { ManualEjections.Remove(__instance.Pointer); pending = null; }
            BoltState? frame = null;
            bool sharesConfirmedPull = false;
            if (hands == 0)
            {
                if (_bolt is { Hands: > 0 } candidate && Valid(candidate) && Same(candidate.Chamber, __instance) &&
                    ReferenceEquals(BoltGrips[candidate.Hands - 1], candidate.Grip))
                {
                    frame = candidate;
                    hands = candidate.Hands;
                }
                if (pending != null)
                {
                    sharesConfirmedPull = true;
                    if (hands == 0) hands = pending.Hands;
                }
            }
            if (hands != 0) state = new ClearState { Ammo = ammo, Hands = hands, BoltFrame = frame, SharesConfirmedPull = sharesConfirmedPull };
        }); __state = state;
    }
    [HarmonyPostfix, HarmonyPatch(typeof(Chamber), nameof(Chamber.TryClearChamber), new[] { typeof(Ammunition) }, new[] { ArgumentType.Out })]
    private static void ChamberClearPostfix(Chamber __instance, bool __result, Ammunition __0, ClearState? __state) => Safe(() =>
    {
        if (Local() == null || !__result || !Valid(__state) || !Same(__state!.Ammo, __0) || Same(__instance.HeldAmmunition, __0) || Same(__0.HeldChamber, __instance)) return;
        __state.Consumed = true;
        if (ManualEjections.TryGetValue(__instance.Pointer, out var pending) && Same(pending.Ammo, __0)) ManualEjections.Remove(__instance.Pointer);
        if (__state.SharesConfirmedPull) return;
        if (__state.BoltFrame is { } frame && ReferenceEquals(_bolt, frame) && Valid(frame))
        {
            frame.EjectedHands |= __state.Hands;
            return;
        }
        PlayHands(__state.Hands, "BulletEject");
    });
    #endregion

    #region Melee impact and explicit assisted grenade throw
    [HarmonyPrefix, HarmonyPatch(typeof(MeleeHitTrigger), nameof(MeleeHitTrigger.ProcessMeleeHit), new[] { typeof(Collider) })]
    private static void MeleePrefix(MeleeHitTrigger __instance, out MeleeState? __state)
    {
        MeleeState? state = null;
        Safe(() =>
        {
            if (__instance.hasHitThisSwing || __instance.meleeWeapon == null) return;
            int hands = ObjectHands(__instance.meleeWeapon.grabbableObject);
            if (hands != 0) state = new MeleeState { Hands = hands, Before = __instance.hasHitThisSwing, Name = "MeleeHit" };
        }); __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MeleeHitTrigger), nameof(MeleeHitTrigger.ProcessMeleeHit), new[] { typeof(Collider) })]
    private static void MeleePostfix(MeleeHitTrigger __instance, MeleeState? __state) => Safe(() =>
    {
        if (!Valid(__state) || __state!.Before || !__instance.hasHitThisSwing) return;
        __state.Consumed = true; PlayHands(__state.Hands, __state.Name);
    });

    private static ThrowScope? CaptureThrowRelease(GrabbableAutoThrowBehaviour source, float buttonValue)
    {
        if (!source.isTriggered || !source.CanReceiveInput || !float.IsFinite(buttonValue) ||
            !float.IsFinite(source.inputReleaseThreshold) || buttonValue > source.inputReleaseThreshold) return null;

        var input = _anchorInput;
        if (input == null || input.Hands == 0) return null;
        var player = Local();
        var item = source.grabbableObject;
        var network = source.networkObject;
        if (player == null || item == null || network == null || !ReferenceEquals(_anchorInput, input) ||
            input.Generation != _generation || !Same(source.playerGrabbableAutoThrowComponent?.playerBehaviour, player) ||
            (network.IsValid && network.Ownership?.IsLocallyOwned != true)) return null;

        // Native picks its aim pose before ReleaseAll, which can reset activeGrabbyHandType.
        var hand = source.activeGrabbyHandType switch
        {
            Quack.VR.Runtime.HandType.Left => player.LeftGrabbyHand,
            Quack.VR.Runtime.HandType.Right => player.RightGrabbyHand,
            _ => null
        };
        var anchor = input.Anchor;
        if (hand == null || !anchor.IsGrabbed || !Same(anchor.Owner, item) || !Same(anchor.GrabbingHand, hand) ||
            !Same(hand.CurrentlyGrabbedObject, item) || !Same(hand.CurrentlyGrabbedAnchor, anchor)) return null;

        bool grenade = item.GetComponent<NetworkFragGrenade>() != null || item.GetComponent<NetworkZavrImpactGrenade>() != null;
        if (!grenade && source.throwButton != Quack.VR.Runtime.Input.GrabbableInputReceiverButton.Trigger) return null;
        return new ThrowScope { Source = source, Item = item, Player = player, Hands = input.Hands,
            Name = grenade ? "GrenadeThrow" : "ThrowItem" };
    }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableAutoThrowBehaviour), nameof(GrabbableAutoThrowBehaviour.UpdateThrowButtonValue), new[] { typeof(float) })]
    private static void ThrowInputPrefix(GrabbableAutoThrowBehaviour __instance, float __0, out ThrowScope? __state)
    {
        __state = null;
        try { __state = CaptureThrowRelease(__instance, __0); }
        catch (Exception error) { LogPatchError(error); }
        if (__state == null && _throw == null) return;
        __state ??= new ThrowScope { Source = __instance }; // A rejected nested update must not borrow its parent's input.
        __state.Parent = _throw;
        _throw = __state;
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(GrabbableAutoThrowBehaviour), nameof(GrabbableAutoThrowBehaviour.UpdateThrowButtonValue), new[] { typeof(float) })]
    private static Exception? ThrowInputFinalizer(Exception? __exception, ThrowScope? __state)
    { if (__state != null && ReferenceEquals(_throw, __state)) _throw = __state.Parent; return __exception; }

    [HarmonyPrefix, HarmonyPatch(typeof(GrabbableAutoThrowBehaviour), nameof(GrabbableAutoThrowBehaviour.Throw), new[] { typeof(float), typeof(Vector3), typeof(Vector3) })]
    private static void ThrowCommitPrefix(GrabbableAutoThrowBehaviour __instance, float __0, Vector3 __1, Vector3 __2, out ThrowScope? __state)
    {
        __state = null;
        if (_throw is not { Hands: > 0, Claimed: false, Item: { } item } scope) return;
        try
        {
            if (!Same(scope.Player, Local()) || !ReferenceEquals(_throw, scope) || !Valid(scope) ||
                !Same(scope.Source, __instance) || !Same(item, __instance.grabbableObject) || item.IsGrabbed || item.IsAttachedToSlot ||
                !float.IsFinite(__0) || __0 <= 0 || !Finite(__1) || !Finite(__2)) return;
            float directionLength = __2.sqrMagnitude;
            if (!float.IsFinite(directionLength) || directionLength <= 1e-12f) return;
            scope.Claimed = true;
            __state = scope;
        }
        catch (Exception error) { LogPatchError(error); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(GrabbableAutoThrowBehaviour), nameof(GrabbableAutoThrowBehaviour.Throw), new[] { typeof(float), typeof(Vector3), typeof(Vector3) })]
    private static void ThrowCommitPostfix(GrabbableAutoThrowBehaviour __instance, ThrowScope? __state)
    {
        if (__state is not { Claimed: true, Item: { } item }) return;
        try
        {
            if (!Same(__state.Player, Local()) || !ReferenceEquals(_throw, __state) || !Valid(__state) ||
                !Same(__state.Source, __instance) || !Same(item, __instance.grabbableObject) || item.IsGrabbed || item.IsAttachedToSlot) return;
            __state.Consumed = true;
            PlayHands(__state.Hands, __state.Name);
        }
        catch (Exception error) { LogPatchError(error); }
    }
    #endregion

    #region Confirmed explosive pin and trip mine placement
    // No effect is attached to releasing a trigger or dropping an ordinary object.
    private sealed class ExpansionPinState : ActionState
    {
        public Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour Source = null!;
    }
    private sealed class ExpansionTripState : ActionState
    {
        public ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour Source = null!;
    }
    private static int ExpansionAnchorHand(GrabAnchor? anchor, GrabbableObject? expectedOwner = null)
    {
        if (anchor == null || !anchor.IsGrabbed || anchor.Owner == null || anchor.GrabbingHand == null ||
            (expectedOwner != null && !Same(anchor.Owner, expectedOwner)) ||
            !Same(anchor.GrabbingHand.CurrentlyGrabbedObject, anchor.Owner)) return 0;
        return LocalHand(anchor.GrabbingHand);
    }

    private static bool ExpansionOwned(Quack.NetMagic.Runtime.NetworkObjects.NetworkBehaviour source) =>
        source.IsInitialized && source.Ownership != null && source.Ownership.IsLocallyOwned;

    [HarmonyPrefix, HarmonyPatch(typeof(Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour), nameof(Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour.PullPin), new Type[] { })]
    private static void ExpansionPinPrefix(Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour __instance, out ExpansionPinState? __state)
    {
        ExpansionPinState? state = null;
        Safe(() =>
        {
            if (Local() == null || !ExpansionOwned(__instance) || __instance.isSpent == null || __instance.isSpent.Value) return;
            int hands = ExpansionAnchorHand(__instance.grabAnchor);
            if (hands != 0) state = new ExpansionPinState { Source = __instance, Hands = hands };
        });
        __state = state;
    }
    [HarmonyPostfix, HarmonyPatch(typeof(Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour), nameof(Gameplay.Weapons.Explosives.NetworkExplosivePinBehaviour.PullPin), new Type[] { })]
    private static void ExpansionPinPostfix(ExpansionPinState? __state) => Safe(() =>
    {
        if (Local() == null || !Valid(__state) || !ExpansionOwned(__state!.Source) ||
            __state.Source.isSpent == null || !__state.Source.isSpent.Value) return;
        __state.Consumed = true;
        PlayHands(__state.Hands, "GrenadePinPull");
    });

    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour.HandleValidLineDrawn), new[] { typeof(Vector3), typeof(Vector3) })]
    private static void ExpansionTripPrefix(ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour __instance, out ExpansionTripState? __state)
    {
        ExpansionTripState? state = null;
        Safe(() =>
        {
            if (Local() == null || !ExpansionOwned(__instance) || __instance.IsPrimed) return;
            var input = __instance.tripMineInputBehaviour;
            // The native input callback emits this event before CancelLine resets
            // these fields. Invalid or cancelled drawing is never placement.
            if (input == null || !input.isTriggerHeld || !input.isValidStartingPoint || !input.isValidEndPoint) return;
            int hands = ExpansionAnchorHand(input.grabAnchor, __instance.grabbableObject);
            if (hands != 0) state = new ExpansionTripState { Source = __instance, Hands = hands };
        });
        __state = state;
    }
    [HarmonyPostfix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour), nameof(ZombieArmyVR.Gameplay.Weapons.Explosives.Mines.NetworkTripMineBehaviour.HandleValidLineDrawn), new[] { typeof(Vector3), typeof(Vector3) })]
    private static void ExpansionTripPostfix(ExpansionTripState? __state) => Safe(() =>
    {
        if (Local() == null || !Valid(__state) || !ExpansionOwned(__state!.Source) || !__state.Source.IsPrimed) return;
        __state.Consumed = true;
        PlayHands(__state.Hands, "TripMinePlace");
    });

    #endregion

    #region Confirmed teleport arrivals
    private sealed class ScriptTeleport : ActionState
    {
        public PlayerBehaviour Player = null!;
        public XrRig Rig = null!;
        public Transform Root = null!;
        public Transform Destination = null!;
        public SharedValueController<Il2CppSystem.ValueTuple<float, Color>> Fade = null!;
        public Vector3 Before;
        public bool StartedFade;
    }

    private sealed class DropTeleport : ActionState
    {
        public PlayerBehaviour Player = null!;
        public DropDownArea Source = null!;
    }

    private sealed class LocomotionTeleport : ActionState
    {
        public PlayerBehaviour Player = null!;
        public PlayerMovementDriver Mover = null!;
        public PlayerTeleportMovementDriver Driver = null!;
        public PlayerPositionInformation PositionInfo = null!;
        public Vector3 Target;
        public Vector3 Before;
    }

    private static ScriptTeleport? _scriptTeleport;
    private static DropTeleport? _dropTeleport;
    [ThreadStatic] private static PlayerTeleportMovementDriver? _teleportInput;
    private static LocomotionTeleport? _locomotionTeleport;

    private static bool CloseTeleportPosition(Vector3 a, Vector3 b) => (a - b).sqrMagnitude <= 0.0001f;

    [HarmonyPrefix, HarmonyPatch(typeof(TeleportPlayersAction), nameof(TeleportPlayersAction.TeleportLocalPlayer), new[] { typeof(XrRig) })]
    private static void ScriptTeleportPrefix(TeleportPlayersAction __instance, XrRig __0) => Safe(() =>
    {
        if (__0 == null || Local() is not { } player || !CoreSystems.TryGetXrRig(out var rig) || !Same(rig, __0)) return;
        var root = __0.transform.parent;
        var destination = __instance.targetDestination;
        var fade = __instance.fadeController;
        if (root == null || destination == null || fade == null) return;
        _scriptTeleport = new ScriptTeleport { Player = player, Rig = rig, Root = root, Destination = destination, Fade = fade };
    });

    [HarmonyPrefix, HarmonyPatch(typeof(ScreenFadeAnimator), nameof(ScreenFadeAnimator.FadeTo), new[]
        { typeof(float), typeof(Color), typeof(float), typeof(SharedValueController<Il2CppSystem.ValueTuple<float, Color>>), typeof(bool), typeof(bool) })]
    private static void TeleportFadePrefix(float __0, SharedValueController<Il2CppSystem.ValueTuple<float, Color>> __3) => Safe(() =>
    {
        var move = _scriptTeleport;
        if (!Valid(move) || !Same(move!.Fade, __3) || !Same(Local(), move.Player) || !Valid(move) ||
            !CoreSystems.TryGetXrRig(out var rig) || !Same(rig, move.Rig) || !Same(rig.transform.parent, move.Root)) return;
        if (__0 > 0f && !move.StartedFade)
        {
            move.Before = move.Root.position;
            move.StartedFade = Finite(move.Before);
            return;
        }
        if (__0 != 0f || !move.StartedFade) return;
        // The narrative action writes the rig parent position before requesting this clear fade.
        if (move.Destination == null) return;
        Vector3 after = move.Root.position;
        if (CloseTeleportPosition(move.Before, after) || !CloseTeleportPosition(after, move.Destination.position)) return;
        _scriptTeleport = null;
        move.Consumed = true;
        Play("SceneTeleport");
    });

    [HarmonyPrefix, HarmonyPatch(typeof(DropDownArea), nameof(DropDownArea.TeleportLocalPlayer), new Type[] { })]
    private static void DropTeleportPrefix(DropDownArea __instance) => Safe(() =>
    {
        if (Local() is { } player && __instance.targetDestination != null)
            _dropTeleport = new DropTeleport { Player = player, Source = __instance };
    });

    [HarmonyPrefix, HarmonyPatch(typeof(DropDownArea), nameof(DropDownArea.CancelTeleportToken), new Type[] { })]
    private static void DropTeleportCancelPrefix(DropDownArea __instance) => Safe(() =>
    {
        if (Same(_dropTeleport?.Source, __instance)) _dropTeleport = null;
    });

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerMovementDriver), nameof(PlayerMovementDriver.ZombieArmyVR_Player_IPlayerMover_SetPlayerPosition),
        new[] { typeof(Vector3), typeof(float), typeof(bool) })]
    private static void DropPositionPrefix(PlayerMovementDriver __instance, Vector3 __0, bool __2, out (DropTeleport? Move, Vector3 Before) __state)
    {
        (DropTeleport? Move, Vector3 Before) capture = default;
        Safe(() =>
        {
            var move = _dropTeleport;
            if (!__2 || !Valid(move) || !Same(move!.Source.movementDriver, __instance) ||
                !Same(Local(), move.Player) || !Same(__instance.PlayerBehaviour, move.Player) || !Valid(move)) return;
            var destination = move.Source.targetDestination;
            if (destination == null || !CloseTeleportPosition(__0, destination.position)) return;
            var before = __instance.FootPosition;
            if (Finite(before)) capture = (move, before);
        });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerMovementDriver), nameof(PlayerMovementDriver.ZombieArmyVR_Player_IPlayerMover_SetPlayerPosition),
        new[] { typeof(Vector3), typeof(float), typeof(bool) })]
    private static void DropPositionPostfix(PlayerMovementDriver __instance, (DropTeleport? Move, Vector3 Before) __state) => Safe(() =>
    {
        var move = __state.Move;
        if (!Valid(move) || !ReferenceEquals(_dropTeleport, move) || !Same(Local(), move!.Player) || !Valid(move)) return;
        _dropTeleport = null;
        Vector3 after = __instance.FootPosition;
        if (!Finite(after) || CloseTeleportPosition(after, __state.Before)) return;
        move.Consumed = true;
        _locomotionTeleport = null;
        Play("SceneTeleport");
    });

    private static bool CurrentTeleportMover(LocomotionTeleport move, PlayerMovementDriver mover) =>
        Same(mover, move.Mover) && Same(Local(), move.Player) && Valid(move) && Same(mover.PlayerBehaviour, move.Player) &&
        Same(mover.currentMovementDriver, move.Driver) && Same(mover.PositionInformation, move.PositionInfo) &&
        Same(move.Driver.playerPositionInformation, move.PositionInfo);

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerTeleportMovementDriver), nameof(PlayerTeleportMovementDriver.UpdateInput), new Type[] { })]
    private static void TeleportInputPrefix(PlayerTeleportMovementDriver __instance, out PlayerTeleportMovementDriver? __state)
    {
        __state = _teleportInput;
        _teleportInput = null;
        Safe(() =>
        {
            if (__instance.wasForwardHeld && __instance.hasValidTarget) _teleportInput = __instance;
        });
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(PlayerTeleportMovementDriver), nameof(PlayerTeleportMovementDriver.UpdateInput), new Type[] { })]
    private static Exception? TeleportInputFinalizer(Exception? __exception, PlayerTeleportMovementDriver? __state)
    {
        _teleportInput = __state;
        return __exception;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerMovementDriver), nameof(PlayerMovementDriver.SetAutoMoving), new[] { typeof(bool) })]
    private static void AutoMovePrefix(PlayerMovementDriver __instance, bool __0,
        out (LocomotionTeleport? Start, LocomotionTeleport? Finish, Vector3? End) __state)
    {
        (LocomotionTeleport? Start, LocomotionTeleport? Finish, Vector3? End) capture = default;
        Safe(() =>
        {
            if (__0)
            {
                var driver = _teleportInput;
                if (driver == null || driver.wasForwardHeld || __instance.IsAutoMoving || Local() is not { } player ||
                    !Same(driver.playerBehaviour, player) || !Same(driver.playerMover, __instance) ||
                    !Same(__instance.PlayerBehaviour, player) || !Same(__instance.currentMovementDriver, driver)) return;
                var positionInfo = __instance.PositionInformation;
                Vector3 target = driver.lastValidTarget, before = __instance.FootPosition;
                if (positionInfo != null && Same(driver.playerPositionInformation, positionInfo) && Finite(target) && Finite(before))
                    capture.Start = new LocomotionTeleport { Player = player, Mover = __instance, Driver = driver, PositionInfo = positionInfo, Target = target, Before = before };
                return;
            }

            var finish = _locomotionTeleport;
            if (finish == null || !Same(__instance, finish.Mover) || !__instance.IsAutoMoving) return;
            capture.Finish = finish;
            // Blink and path travel both commit this native target before clearing auto-move.
            if (CurrentTeleportMover(finish, __instance) && !finish.Driver.cancelFlagSet &&
                CloseTeleportPosition(finish.PositionInfo.SnapBackFootPosition, finish.Target)) capture.End = __instance.FootPosition;
        });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerMovementDriver), nameof(PlayerMovementDriver.SetAutoMoving), new[] { typeof(bool) })]
    private static void AutoMovePostfix(PlayerMovementDriver __instance, bool __0,
        (LocomotionTeleport? Start, LocomotionTeleport? Finish, Vector3? End) __state) => Safe(() =>
    {
        if (__0)
        {
            if (__state.Start is { } start && __instance.IsAutoMoving && CurrentTeleportMover(start, __instance))
                _locomotionTeleport = start;
            return;
        }

        var finish = __state.Finish;
        if (finish == null || !ReferenceEquals(_locomotionTeleport, finish) || __instance.IsAutoMoving) return;
        _locomotionTeleport = null;
        if (__state.End is not { } end || !Finite(end) || CloseTeleportPosition(end, finish.Before) ||
            !CurrentTeleportMover(finish, __instance) || finish.Driver.cancelFlagSet) return;
        finish.Consumed = true;
        Play("LocomotionTeleport");
    });
    #endregion

    #region Scene controls
    private static readonly Dictionary<nint, LeverCycle> LeverCycles = new();
    private sealed class LeverCycle : ActionState
    {
        public SlidingLever Lever = null!;
        public GrabbyHand Hand = null!;
        public GrabAnchor Anchor = null!;
        public int LastEndpoint = -1;
    }

    private static bool IsLeverGrip(SlidingLever lever, GrabAnchor anchor, GrabbyHand hand) =>
        Same(anchor.Owner, lever.grabbableObject) && Same(lever.followTransform, hand.transformTracker?.DefaultFollowTarget) &&
        ((anchor.IsBeingGrabbed && Same(anchor.GrabProcessHand, hand)) ||
         (anchor.IsGrabbed && Same(anchor.GrabbingHand, hand) && Same(hand.CurrentlyGrabbedAnchor, anchor) &&
          Same(hand.CurrentlyGrabbedObject, lever.grabbableObject)));

    [HarmonyPostfix, HarmonyPatch(typeof(SlidingLever), nameof(SlidingLever.HandleAnchorGrabStarted), new[] { typeof(GrabEvent) })]
    private static void LeverGrabPostfix(SlidingLever __instance, GrabEvent __0) => Safe(() =>
    {
        if (__0 == null || __0.Hand == null || __0.Anchor == null || !__instance.isGrabbed ||
            !Same(__0.Object, __instance.grabbableObject) || !IsLeverGrip(__instance, __0.Anchor, __0.Hand)) return;
        int hands = LocalHand(__0.Hand);
        if (hands == 0) return;
        if (LeverCycles.TryGetValue(__instance.Pointer, out var current) && Valid(current) &&
            Same(current.Lever, __instance) && Same(current.Hand, __0.Hand) && Same(current.Anchor, __0.Anchor)) return;
        if (LeverCycles.Count >= 64) LeverCycles.Clear();
        LeverCycles[__instance.Pointer] = new LeverCycle { Lever = __instance, Hand = __0.Hand, Anchor = __0.Anchor, Hands = hands };
    });

    [HarmonyPrefix, HarmonyPatch(typeof(SlidingLever), nameof(SlidingLever.HandleAnchorReleased), new[] { typeof(ReleaseEvent) })]
    private static void LeverReleasePrefix(SlidingLever __instance, ReleaseEvent __0) => Safe(() =>
    {
        if (__0 != null && LeverCycles.TryGetValue(__instance.Pointer, out var cycle) &&
            Same(cycle.Hand, __0.Hand) && Same(cycle.Anchor, __0.Anchor)) LeverCycles.Remove(__instance.Pointer);
    });

    [HarmonyPrefix, HarmonyPatch(typeof(SlidingLever), nameof(SlidingLever.TrackGrabbingHand), new Type[] { })]
    private static void LeverTrackPrefix(SlidingLever __instance, out (LeverCycle? Cycle, float Before, float Min, float Max) __state)
    {
        (LeverCycle? Cycle, float Before, float Min, float Max) capture = default;
        Safe(() =>
        {
            if (!LeverCycles.TryGetValue(__instance.Pointer, out var cycle) || !Valid(cycle) || !Same(cycle.Lever, __instance) ||
                !__instance.isGrabbed || __instance.isLocked || !ExpansionOwned(__instance) ||
                LocalHand(cycle.Hand) != cycle.Hands || !Valid(cycle) || !IsLeverGrip(__instance, cycle.Anchor, cycle.Hand)) return;
            var limits = __instance.angleLimits;
            float before = __instance.prevAngle;
            if (limits == null || !float.IsFinite(before)) return;
            float min = limits.From, max = limits.To;
            if (float.IsFinite(min) && float.IsFinite(max) && min < max) capture = (cycle, before, min, max);
        });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SlidingLever), nameof(SlidingLever.TrackGrabbingHand), new Type[] { })]
    private static void LeverTrackPostfix(SlidingLever __instance, (LeverCycle? Cycle, float Before, float Min, float Max) __state) => Safe(() =>
    {
        var cycle = __state.Cycle;
        if (!Valid(cycle) || LocalHand(cycle!.Hand) != cycle.Hands || !Valid(cycle)) return;
        // The native tracking call snaps to the exact bounds before queuing its endpoint RPC.
        float after = __instance.prevAngle;
        if (!float.IsFinite(after) || MathF.Abs(after - __state.Before) <= Mathf.Epsilon) return;
        int endpoint = MathF.Abs(after - __state.Min) < Mathf.Epsilon ? 0 :
            MathF.Abs(after - __state.Max) < Mathf.Epsilon ? 1 : -1;
        if (cycle.LastEndpoint == endpoint) return;
        cycle.LastEndpoint = endpoint;
        if (endpoint >= 0) PlayHands(cycle.Hands, "LeverActivate");
    });

    private sealed class SceneButtonState : ActionState { public GrabbyHand Hand = null!; }

    private static bool IsHandCollider(GrabbyHand? hand, Collider other)
    {
        var colliders = hand?.handColliders;
        if (colliders == null) return false;
        for (int i = 0; i < colliders.Length; i++)
            if (Same(colliders[i], other)) return true;
        return false;
    }

    private static SceneButtonState? CaptureSceneButton(Collider other)
    {
        if (other == null || Local() is not { } player) return null;
        var left = player.LeftGrabbyHand;
        if (IsHandCollider(left, other)) return new SceneButtonState { Hand = left, Hands = 1 };
        var right = player.RightGrabbyHand;
        return IsHandCollider(right, other) ? new SceneButtonState { Hand = right, Hands = 2 } : null;
    }

    private static void ConfirmSceneButton(SceneButtonState? state)
    {
        if (!Valid(state) || LocalHand(state!.Hand) != state.Hands || !Valid(state)) return;
        state.Consumed = true;
        PlayHands(state.Hands, "SceneButtonPress");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(Interactive3DButton), nameof(Interactive3DButton.OnTriggerEnter), new[] { typeof(Collider) })]
    private static void SceneButtonPrefix(Interactive3DButton __instance, Collider __0, out SceneButtonState? __state)
    {
        SceneButtonState? capture = null;
        Safe(() => { if (!__instance.isPressed) capture = CaptureSceneButton(__0); });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(Interactive3DButton), nameof(Interactive3DButton.OnTriggerEnter), new[] { typeof(Collider) })]
    private static void SceneButtonPostfix(Interactive3DButton __instance, SceneButtonState? __state) => Safe(() =>
    { if (__state != null && __instance.isPressed) ConfirmSceneButton(__state); });

    [HarmonyPrefix, HarmonyPatch(typeof(SkullButton), nameof(SkullButton.OnTriggerEnter), new[] { typeof(Collider) })]
    private static void SkullButtonPrefix(SkullButton __instance, Collider __0, out SceneButtonState? __state)
    {
        SceneButtonState? capture = null;
        Safe(() => { if (!__instance.activated) capture = CaptureSceneButton(__0); });
        __state = capture;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SkullButton), nameof(SkullButton.OnTriggerEnter), new[] { typeof(Collider) })]
    private static void SkullButtonPostfix(SkullButton __instance, SceneButtonState? __state) => Safe(() =>
    { if (__state != null && __instance.activated) ConfirmSceneButton(__state); });
    #endregion

    #region Confirmed syringe use
    private sealed class SyringeMotion : ActionState
    {
        public ZAVRSyringe Syringe = null!;
        public GrabbableObject Item = null!;
        public GrabbyHand Hand = null!;
        public GrabAnchor Anchor = null!;
        public DUCK.Tween.CustomAnimation Animation = null!;
        public Il2CppSystem.Action? Callback;
        public bool Prime;
    }

    private static readonly SyringeMotion?[] SyringeMotions = new SyringeMotion?[2];

    private static void CancelSyringeMotion(ReleaseEvent release)
    {
        for (int i = 0; i < SyringeMotions.Length; i++)
        {
            var motion = SyringeMotions[i];
            if (motion != null && Same(motion.Item, release.Object) && Same(motion.Hand, release.Hand) &&
                Same(motion.Anchor, release.Anchor)) SyringeMotions[i] = null;
        }
    }

    private static DUCK.Tween.CustomAnimation? SyringeAnimation(ZAVRSyringe syringe, bool prime) =>
        prime ? syringe.primeSyringeAnimation : syringe.unprimeSyringeAnimation;

    private static bool SameSyringeGrip(SyringeMotion motion) =>
        motion.Syringe.isGrabbed && !motion.Syringe.IsConsumed &&
        Same(motion.Syringe.grabbingHand, motion.Hand) && Same(motion.Syringe.GrabbableObject, motion.Item) &&
        Same(motion.Hand.CurrentlyGrabbedObject, motion.Item) && Same(motion.Hand.CurrentlyGrabbedAnchor, motion.Anchor) &&
        Same(motion.Anchor.GrabbingHand, motion.Hand) && Same(motion.Anchor.Owner, motion.Item);

    [HarmonyPrefix, HarmonyPatch(typeof(SyringePlunger), nameof(SyringePlunger.UpdateTriggerValue), new[] { typeof(float) })]
    private static void SyringeMotionInputPrefix(SyringePlunger __instance, float __0, out SyringeMotion? __state)
    {
        __state = null;
        try
        {
            // Native ReceiveInput passes either the trigger value or secondary-button hold (0/1).
            var syringe = __instance.syringe;
            if (syringe == null || syringe.IsConsumed || !syringe.isGrabbed) return;
            bool prime = !syringe.IsPrimed;
            if (prime ? !(__0 >= __instance.triggerExecuteFocusThreshold) :
                __instance.latchPrimedState || !(__0 <= __instance.triggerReleaseFocusThreshold)) return;
            var animation = SyringeAnimation(syringe, prime);
            if (animation == null || animation.IsPlaying) return;
            var item = syringe.GrabbableObject;
            var hand = syringe.grabbingHand;
            var anchor = hand?.CurrentlyGrabbedAnchor;
            if (hand == null || item == null || anchor == null || !Same(hand.CurrentlyGrabbedObject, item) ||
                !Same(anchor.Owner, item) || !Same(anchor.GrabbingHand, hand)) return;
            int hands = LocalHand(hand);
            if (hands != 0) __state = new SyringeMotion { Syringe = syringe, Item = item, Hand = hand,
                Anchor = anchor, Animation = animation, Callback = animation.onCompleteCallback, Hands = hands, Prime = prime };
        }
        catch (Exception error) { LogPatchError(error); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SyringePlunger), nameof(SyringePlunger.UpdateTriggerValue), new[] { typeof(float) })]
    private static void SyringeMotionInputPostfix(SyringePlunger __instance, SyringeMotion? __state)
    {
        if (__state == null) return;
        try
        {
            if (LocalHand(__state.Hand) != __state.Hands || !Valid(__state) || !Same(__instance.syringe, __state.Syringe) ||
                !SameSyringeGrip(__state) || !Same(SyringeAnimation(__state.Syringe, __state.Prime), __state.Animation) ||
                !__state.Animation.IsPlaying) return;
            var callback = __state.Animation.onCompleteCallback;
            if (callback == null || Same(callback, __state.Callback)) return;
            __state.Callback = callback;
            SyringeMotions[__state.Hands - 1] = __state;
        }
        catch (Exception error) { LogPatchError(error); }
    }

    [HarmonyPrefix, HarmonyPatch(typeof(ZAVRSyringe), nameof(ZAVRSyringe.SetPrimedState), new[] { typeof(bool) })]
    private static void SyringeMotionFinishPrefix(ZAVRSyringe __instance, bool __0, out SyringeMotion? __state)
    {
        __state = null;
        try
        {
            int hand = LocalHand(__instance.grabbingHand);
            if (hand == 0 || SyringeMotions[hand - 1] is not { } motion || !Valid(motion) ||
                !Same(motion.Syringe, __instance) || motion.Prime != __0 || !SameSyringeGrip(motion) ||
                !Same(SyringeAnimation(__instance, __0), motion.Animation) || motion.Animation.IsPlaying ||
                !Same(motion.Animation.onCompleteCallback, motion.Callback)) return;
            SyringeMotions[hand - 1] = null;
            if (__instance.IsPrimed != __0) __state = motion;
        }
        catch (Exception error) { LogPatchError(error); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(ZAVRSyringe), nameof(ZAVRSyringe.SetPrimedState), new[] { typeof(bool) })]
    private static void SyringeMotionFinishPostfix(ZAVRSyringe __instance, SyringeMotion? __state) => Safe(() =>
    {
        if (__state == null || LocalHand(__state.Hand) != __state.Hands || !Valid(__state) ||
            !SameSyringeGrip(__state) || __instance.IsPrimed != __state.Prime) return;
        __state.Consumed = true;
        PlayHands(__state.Hands, __state.Prime ? "SyringePrime" : "SyringeUnprime");
    });

    private sealed class SyringeInjectState : ActionState
    {
        public PlayerBehaviour Player = null!;
        public int HealthGeneration;
    }
    
    [HarmonyPrefix, HarmonyPatch(typeof(ZAVRSyringe), nameof(ZAVRSyringe.InjectPlayerIfPossible), new Type[] { })]
    private static void SyringeInjectPrefix(ZAVRSyringe __instance, out SyringeInjectState? __state)
    {
        SyringeInjectState? state = null; Safe(() =>
        {
            // Messages are constants on the repeatedly polled path; TraceInteraction owns the limits.
            TraceInteraction("syringe.inject.entry", "InjectPlayerIfPossible prefix reached");
            if (__instance.IsInjecting)
            {
                TraceInteraction("syringe.inject.already", "Already injecting: native true is not a new use"); return;
            }
            var player = Local();
            if (player == null) { TraceInteraction("syringe.inject.no-player", "No local player"); return; }
            var hand = __instance.grabbingHand;
            int hands = Same(hand, player.LeftGrabbyHand) ? 1 : Same(hand, player.RightGrabbyHand) ? 2 : 0;
            if (hands == 0) { TraceInteraction("syringe.inject.no-hand", "No proven local operating hand"); return; }
            if (!__instance.isGrabbed || !Same(hand?.CurrentlyGrabbedObject, __instance.GrabbableObject))
            {
                TraceInteraction("syringe.inject.not-held", "Syringe is not currently held by its recorded operating hand"); return;
            }
            // Native still checks priming, attachment, authority, angle and target acceptance.
            state = new SyringeInjectState { Player = player, Hands = hands, HealthGeneration = _healthGeneration };
        }); __state = state;
    }
    
    [HarmonyPostfix, HarmonyPatch(typeof(ZAVRSyringe), nameof(ZAVRSyringe.InjectPlayerIfPossible), new Type[] { })]
    private static void SyringeInjectPostfix(ZAVRSyringe __instance, bool __result, SyringeInjectState? __state) => Safe(() =>
    {
        if (__state == null || __state.Consumed) return;
        var player = Local();
        if (!Valid(__state) || player == null || !Same(player, __state.Player) || __state.HealthGeneration != _healthGeneration)
        {
            __state.Consumed = true;
            TraceInteraction("syringe.inject.stale", "Player or health lifecycle changed during injection"); return;
        }
        __state.Consumed = true; // Consume before logging/SDK callbacks.
        if (!__result) { TraceInteraction("syringe.inject.rejected", "Native rejected injection: no accepted new cycle"); return; }
        if (!__instance.IsInjecting)
        {
            TraceInteraction("syringe.inject.no-transition", "Native returned true without an active false-to-true injection transition"); return;
        }
        // Native success sets IsInjecting before StartInjectionTimer. It also sets IsConsumed
        // for a single-use syringe: consumed=true must not suppress this confirmation.
        TraceInteraction("syringe.inject.confirmed", "Native accepted a new injection cycle; health gain is checked separately");
        PlayHands(__state.Hands, "SyringeUse");
    });
    #endregion

    #region Additional player state edges
    // Plugin class members. These use actual component identity and finite body events.
    // No periodic worker or SDK loop is introduced. Existing lifecycle helpers remain authoritative.
    private sealed class FocusEdgeState : ActionState
    {
        public PlayerBehaviour Player = null!;
        public ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput Input = null!;
        public Quack.Attack.Runtime.GunScope.GunScopeBehaviour Scope = null!;
    }
    private sealed class LowHealthEdgeState : ActionState
    {
        public PlayerBehaviour Player = null!;
        public PlayerHealthBehaviour Health = null!;
        public HealthChange Change = null!;
        public float Threshold;
    }
    private sealed class ObstacleEdgeState : ActionState
    {
        public PlayerBehaviour Player = null!;
        public PlayerMovementDriver Driver = null!;
        public HeadWallIntersectShroud Shroud = null!;
    }
    
    private static bool PlayerStateReady(PlayerBehaviour player)
    {
        var health = player.GetComponent<PlayerHealthBehaviour>();
        return health != null && !health.IsDead && !health.IsIncapacitated;
    }
    
    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput), nameof(ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput.SetFocusModeEnabled), new[] { typeof(bool) })]
    private static void FocusEdgePrefix(ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput __instance, bool __0, out FocusEdgeState? __state)
    {
        FocusEdgeState? state = null;
        Safe(() =>
        {
            var player = Local();
            if (player == null || !__0 || !PlayerStateReady(player)) return;
            var stamina = player.GetComponent<PlayerStaminaBehaviour>();
            var scope = __instance.ScopeBehaviour;
            if (stamina == null || !Same(stamina, __instance.playerStaminaBehaviour) || scope == null || scope.IsFocusing ||
                !scope.InScopeMode || !__instance.IsHeld || FiringHands(__instance.gunObject) == 0) return;
            state = new FocusEdgeState { Player = player, Input = __instance, Scope = scope };
        }); __state = state;
    }
    
    [HarmonyPostfix, HarmonyPatch(typeof(ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput), nameof(ZombieArmyVR.Gameplay.Weapons.Guns.Scopes.ScopeTriggerHandInput.SetFocusModeEnabled), new[] { typeof(bool) })]
    private static void FocusEdgePostfix(FocusEdgeState? __state) => Safe(() =>
    {
        var player = Local();
        if (!Valid(__state) || !Same(player, __state!.Player) || player == null || !PlayerStateReady(player) ||
            !Same(__state.Input.ScopeBehaviour, __state.Scope) || !__state.Scope.IsFocusing || !__state.Scope.InScopeMode ||
            !Same(player.GetComponent<PlayerStaminaBehaviour>(), __state.Input.playerStaminaBehaviour) ||
            !__state.Input.IsHeld || FiringHands(__state.Input.gunObject) == 0 || !Valid(__state)) return;
        __state.Consumed = true;
        Play("FocusStart");
    });
    
    // The original local low-health audio enters at 0 < CurrentHealth < MaxHealth / 3.
    // Preserve that exact gameplay threshold, emitting only a real damage crossing.
    [HarmonyPrefix, HarmonyPatch(typeof(ZombieArmyVR.PlayerSharedAudio), nameof(ZombieArmyVR.PlayerSharedAudio.HandleHealthChanged), new[] { typeof(HealthChangeEvent) })]
    private static void LowHealthEdgePrefix(ZombieArmyVR.PlayerSharedAudio __instance, HealthChangeEvent __0, out LowHealthEdgeState? __state)
    {
        LowHealthEdgeState? state = null;
        Safe(() =>
        {
            var player = Local(); var health = player?.GetComponent<PlayerHealthBehaviour>();
            var change = __0?.HealthChange;
            if (player == null || health == null || !Same(health, __instance.playerHealthBehaviour) || !PlayerStateReady(player) ||
                change == null || __0?.HitData == null || change.IntendedHealthChangeType != HealthChangeType.Attack) return;
            float threshold = health.MaxHealth / 3f, old = change.OldHealth, current = change.NewHealth;
            if (!float.IsFinite(threshold) || threshold <= 0 || !float.IsFinite(old) || !float.IsFinite(current) ||
                old < threshold || current <= 0 || current >= threshold || current >= old) return;
            state = new LowHealthEdgeState { Player = player, Health = health, Change = change, Threshold = threshold, Generation = _healthGeneration };
        }); __state = state;
    }
    
    [HarmonyPostfix, HarmonyPatch(typeof(ZombieArmyVR.PlayerSharedAudio), nameof(ZombieArmyVR.PlayerSharedAudio.HandleHealthChanged), new[] { typeof(HealthChangeEvent) })]
    private static void LowHealthEdgePostfix(LowHealthEdgeState? __state) => Safe(() =>
    {
        var player = Local();
        if (__state == null || __state.Consumed || __state.Generation != _healthGeneration || !Same(player, __state.Player) || player == null ||
            !Same(player.GetComponent<PlayerHealthBehaviour>(), __state.Health) || !PlayerStateReady(player) ||
            !float.IsFinite(__state.Health.CurrentHealth) || !float.IsFinite(__state.Health.MaxHealth) || __state.Health.MaxHealth <= 0 ||
            __state.Health.CurrentHealth <= 0 || __state.Health.CurrentHealth >= __state.Threshold ||
            !Once("low-health-edge", __state.Change)) return;
        __state.Consumed = true;
        Play("PlayerLowHealth");
    });
    
    [HarmonyPrefix, HarmonyPatch(typeof(HeadWallIntersectShroud), nameof(HeadWallIntersectShroud.SetHeadWallIntersection), new[] { typeof(bool), typeof(float), typeof(float) })]
    private static void ObstacleEdgePrefix(HeadWallIntersectShroud __instance, bool __0, out ObstacleEdgeState? __state)
    {
        ObstacleEdgeState? state = null;
        Safe(() =>
        {
            var player = Local(); var driver = player?.GetComponent<PlayerMovementDriver>();
            if (player == null || driver == null || !__0 || !PlayerStateReady(player) || !Same(driver.PlayerBehaviour, player) ||
                !Same(driver.headWallIntersectShroud, __instance) || !driver.IsInitialized || !driver.AreInputActionsEnabled ||
                !driver.isMovementEnabled || __instance.IsEnabled) return;
            state = new ObstacleEdgeState { Player = player, Driver = driver, Shroud = __instance };
        }); __state = state;
    }
    
    [HarmonyPostfix, HarmonyPatch(typeof(HeadWallIntersectShroud), nameof(HeadWallIntersectShroud.SetHeadWallIntersection), new[] { typeof(bool), typeof(float), typeof(float) })]
    private static void ObstacleEdgePostfix(ObstacleEdgeState? __state) => Safe(() =>
    {
        var player = Local();
        if (!Valid(__state) || !Same(player, __state!.Player) || player == null || !PlayerStateReady(player) ||
            !Same(player.GetComponent<PlayerMovementDriver>(), __state.Driver) || !Same(__state.Driver.PlayerBehaviour, player) ||
            !Same(__state.Driver.headWallIntersectShroud, __state.Shroud) || !__state.Driver.IsInitialized ||
            !__state.Driver.AreInputActionsEnabled || !__state.Driver.isMovementEnabled || !__state.Shroud.IsEnabled || !Valid(__state)) return;
        __state.Consumed = true;
        Play("HeadObstacleWarning");
    });
    
    #endregion

    #region Actual health change with same-entry camera snapshot
    private static bool Finite(Vector3 vector) => float.IsFinite(vector.x) && float.IsFinite(vector.y) && float.IsFinite(vector.z);

    private static float? WorldDamageBearing(Transform? origin, Vector3 position, Vector3 forward)
    {
        if (origin == null) return null;
        var source = origin.position - position;
        return Finite(source) ? DirectionMath.CameraBearing(forward.x, forward.z, source.x, source.z) : null;
    }

    private static float? ZombieMeleeBearing(HitData hit, Vector3 position, Vector3 forward)
    {
        try
        {
            if (hit.TryCast<DamageTriggerHitData>() == null) return null;
            var trigger = hit.HealthAffector?.TryCast<DamageTrigger>();
            var triggerAttacker = trigger == null ? null : trigger.GetComponentInParent<ZombieBehaviour>();
            var attacker = triggerAttacker;
            if (attacker == null)
            {
                // The health RPC restores this hit's specific network culprit even when the trigger is absent.
                var culprit = hit.HitCulprit?.TryCast<ZombieHitCulprit>();
                if (culprit != null) attacker = culprit.GetComponentInParent<ZombieBehaviour>();
            }
            // A swinging limb can cross the camera. Prefer the actual attacker's body when available.
            var bearing = attacker == null ? null : WorldDamageBearing(attacker.transform, position, forward);
            if (bearing.HasValue) return bearing;
            return trigger != null && (triggerAttacker != null || trigger.TryCast<ZombieDamageTrigger>() != null)
                ? WorldDamageBearing(trigger.transform, position, forward) : null;
        }
        catch (Exception error) { LogPatchError(error); return null; }
    }

    private static float? DamageAngle(HitData? hit, PlayerBehaviour player, out bool zombieMelee)
    {
        zombieMelee = false;
        var camera = player.XrRig?.RigCamera;
        if (camera == null || hit == null) return null;
        Vector3 forward = camera.transform.forward;
        Vector3 position = camera.transform.position;
        if (!Finite(forward) || !Finite(position)) return null;
        Vector3 source;
        var bullet = hit.TryCast<BulletHitData>();
        if (bullet != null) source = -bullet.Direction; // Native: Normalize(hitPoint - startPosition).
        else
        {
            var explosion = hit.TryCast<ExplosionHitData>();
            if (explosion == null)
            {
                var bearing = ZombieMeleeBearing(hit, position, forward);
                zombieMelee = bearing.HasValue;
                return bearing;
            }
            source = explosion.ExplosionPosition - position;
        }
        if (!Finite(source)) return null;
        return DirectionMath.CameraBearing(forward.x, forward.z, source.x, source.z);
    }

    [HarmonyPrefix, HarmonyPatch(typeof(NetworkDamageable), nameof(NetworkDamageable.NotifyHealthChange), new[] { typeof(HitData), typeof(HealthChange) })]
    private static void HealthPrefix(NetworkDamageable __instance, HitData __0, HealthChange __1, out HealthState? __state)
    {
        HealthState? state = null; Safe(() =>
        {
            if (__1 == null) return;
            var player = Local(); if (player == null) return;
            bool localRecipient = NetworkPlayerService.TryGetLocalPlayerNetworkDamageable(out var local) && Same(local, __instance);
            float old = __1.OldHealth, current = __1.NewHealth;
            if (!float.IsFinite(old) || !float.IsFinite(current) || old == current) return;
            bool heal = current > old && __1.IntendedHealthChangeType == HealthChangeType.Heal && __0 != null;
            if (!localRecipient || current > old && !heal) return;
            var health = localRecipient && !heal && old > 0 && current <= 0 ? Local()?.GetComponent<PlayerHealthBehaviour>() : null;
            bool zombieMelee = false;
            var angle = heal ? null : DamageAngle(__0, player, out zombieMelee);
            state = new HealthState { Player = player, Change = __1, Old = old, New = current, Heal = heal,
                LocalRecipient = localRecipient,
                Angle = angle, ZombieMelee = zombieMelee, Generation = _healthGeneration,
                Health = health, CouldBecomeDowned = health != null && !health.IsDead && !health.IsIncapacitated };
        }); __state = state;
    }
    [HarmonyPostfix, HarmonyPatch(typeof(NetworkDamageable), nameof(NetworkDamageable.NotifyHealthChange), new[] { typeof(HitData), typeof(HealthChange) })]
    private static void HealthPostfix(HealthState? __state) => Safe(() =>
    {
        var player = Local();
        if (player == null || __state == null || !Same(player, __state.Player) || __state.Consumed || __state.Generation != _healthGeneration || !Once("health", __state.Change)) return;
        __state.Consumed = true;
        if (__state.Heal)
        {
            if (__state.LocalRecipient) Safe(() => Play("PlayerHeal"));
            return;
        }
        bool depleted = __state.Old > 0 && __state.New <= 0;
        bool downed = depleted && __state.CouldBecomeDowned && __state.Health != null && __state.Health.IsIncapacitated;
        if (depleted) InvalidateActions();
        if (__state.ZombieMelee) TraceInteraction("damage-source.zombie-melee", "confirmed source=zombie-melee from this hit");
        Observed(__state.Angle.HasValue ? "DirectionalDamage angle=" + __state.Angle.Value.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) : "PlayerDamage source=unknown");
        if (_enabled?.Value != false) _feedback?.Damage(__state.Angle);
        if (downed) Play("PlayerDowned");
    });

    private static bool IsLocalHealth(PlayerHealthBehaviour health) => Same(health.PlayerBehaviour, Local());

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerHealthBehaviour), nameof(PlayerHealthBehaviour.TryRevive), new Type[] { })]
    private static void RevivePrefix(PlayerHealthBehaviour __instance, out LifeState? __state)
    {
        LifeState? state = null; Safe(() => { if (__instance.IsIncapacitated && IsLocalHealth(__instance)) state = new LifeState { Before = true }; }); __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerHealthBehaviour), nameof(PlayerHealthBehaviour.TryRevive), new Type[] { })]
    private static void RevivePostfix(PlayerHealthBehaviour __instance, LifeState? __state) => Safe(() =>
    {
        if (!Valid(__state) || !__state!.Before || __instance.IsIncapacitated || __instance.CurrentHealth <= 0) return;
        __state.Consumed = true; InvalidateActions(); Play("PlayerRevived");
    });

    [HarmonyPrefix, HarmonyPatch(typeof(PlayerHealthBehaviour), nameof(PlayerHealthBehaviour.UpdateLocalIncapacitatedTimer), new[] { typeof(UpdateCoordinator.UpdateType) })]
    private static void DeathPrefix(PlayerHealthBehaviour __instance, out LifeState? __state)
    {
        LifeState? state = null; Safe(() => { if (__instance.IsIncapacitated && !__instance.IsDead && IsLocalHealth(__instance)) state = new LifeState { Before = false }; }); __state = state;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerHealthBehaviour), nameof(PlayerHealthBehaviour.UpdateLocalIncapacitatedTimer), new[] { typeof(UpdateCoordinator.UpdateType) })]
    private static void DeathPostfix(PlayerHealthBehaviour __instance, LifeState? __state) => Safe(() =>
    {
        if (!Valid(__state) || __state!.Before || !__instance.IsDead) return;
        __state.Consumed = true; InvalidateActions(); Play("PlayerDeath");
    });

    [HarmonyPostfix, HarmonyPatch(typeof(PlayerHealthBehaviour), nameof(PlayerHealthBehaviour.OnPlayerHealthReset), new Type[] { })]
    private static void HealthResetPostfix(PlayerHealthBehaviour __instance) => Safe(() => { if (IsLocalHealth(__instance)) ResetState(); });

    [HarmonyPostfix, HarmonyPatch(typeof(NetworkPlayerService), nameof(NetworkPlayerService.OnRemoved), new Type[] { })]
    private static void NetworkRemovedPostfix() => Safe(ResetState);
    #endregion
}
