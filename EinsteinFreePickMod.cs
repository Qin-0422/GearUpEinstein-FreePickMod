using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using SimulationControl;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;

namespace EinsteinFreePickMod
{
    public static class FreePickBootstrap
    {
        private static bool _initialized;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Init()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                var harmony = new Harmony("com.gearup.einstein.freepick");
                harmony.PatchAll(typeof(FreePickBootstrap).Assembly);
                Debug.Log("[EinsteinFreePickMod] Harmony patches applied (Single-player & Co-op lockstep enabled).");
            }
            catch (Exception ex)
            {
                Debug.LogError("[EinsteinFreePickMod] Failed to apply Harmony patches: " + ex);
            }

            FreePickUI.EnsureInstance();
        }
    }

    internal static class FreePickProtocol
    {
        private const int MagicMask = unchecked((int)0xFF000000);
        private const int MagicValue = 0x4E000000;
        public const int KeepUnchanged = 0x3FF; // 1023

        public static int Pack(int offerBufferIdx, int heroDetIdx, int traitDetIdx)
        {
            int o = offerBufferIdx & 0xF;
            int h = (heroDetIdx < 0 ? KeepUnchanged : heroDetIdx) & 0x3FF;
            int t = (traitDetIdx < 0 ? KeepUnchanged : traitDetIdx) & 0x3FF;
            return MagicValue | (o << 20) | (h << 10) | t;
        }

        public static bool TryUnpack(int payload, out int offerBufferIdx, out int heroDetIdx, out int traitDetIdx)
        {
            if ((payload & MagicMask) != MagicValue)
            {
                offerBufferIdx = -1;
                heroDetIdx = -1;
                traitDetIdx = -1;
                return false;
            }

            offerBufferIdx = (payload >> 20) & 0xF;
            heroDetIdx = (payload >> 10) & 0x3FF;
            traitDetIdx = payload & 0x3FF;
            if (heroDetIdx == KeepUnchanged) heroDetIdx = -1;
            if (traitDetIdx == KeepUnchanged) traitDetIdx = -1;
            return true;
        }
    }

    internal static class DeterministicCatalog
    {
        public static List<Entity> GetAllPlayableHeroPrefabs(SimWorldReader reader)
        {
            var result = new List<Entity>();
            var seen = new HashSet<Entity>();

            // Always read from StaticSettings.HeroGridPrefab so order is 100% identical across all co-op clients
            if (reader.Common_GetStaticSettings(out var settingsBlob, out var settingsEntities))
            {
                Entity gridPrefab = BlobAssetEntityRef.GetEntity(settingsEntities, settingsBlob.Value.HeroGridPrefab);
                if (gridPrefab != Entity.Null &&
                    reader.Common_TryGetBuffer<UnlockGridElement>(gridPrefab, out var gridBuffer))
                {
                    for (int i = 0; i < gridBuffer.Length; i++)
                    {
                        Entity unlockElem = gridBuffer[i].Value;
                        if (unlockElem == Entity.Null) continue;
                        if (reader.Common_TryGetComponent<UnlockContentPrefab>(unlockElem, out var content) &&
                            content.ContentPrefab != Entity.Null &&
                            seen.Add(content.ContentPrefab))
                        {
                            result.Add(content.ContentPrefab);
                        }
                    }
                }
            }

            // Fallback: deterministic sort by SimAssetId if HeroGridPrefab was empty
            if (result.Count == 0)
            {
                var all = reader.BundleBuilderHeroPool_GetAllHeroPrefabs(Allocator.Temp);
                var pairs = new List<(Entity Entity, SimAssetId Id)>();
                try
                {
                    for (int i = 0; i < all.Length; i++)
                    {
                        Entity e = all[i];
                        if (e != Entity.Null && seen.Add(e) && reader.Common_TryGetComponent<SimAssetId>(e, out var id))
                        {
                            pairs.Add((e, id));
                        }
                    }
                }
                finally
                {
                    all.Dispose();
                }

                pairs.Sort((a, b) => a.Id.CompareTo(b.Id));
                for (int i = 0; i < pairs.Count; i++)
                {
                    result.Add(pairs[i].Entity);
                }
            }

            return result;
        }

        public static List<Entity> GetAllTraitFamilies(SimWorldReader reader)
        {
            var pairs = new List<(Entity Entity, SimAssetId Id)>();
            var seen = new HashSet<Entity>();

            var allFactions = new NativeList<Entity>(Allocator.Temp);
            try
            {
                reader.Common_GetAllFactionFamilies(allFactions);
                for (int i = 0; i < allFactions.Length; i++)
                {
                    Entity f = allFactions[i];
                    if (f == Entity.Null || !seen.Add(f)) continue;
                    if (!reader.Common_TryGetBuffer<FactionStepElement>(f, out var steps) || steps.IsEmpty) continue;
                    if (!reader.Common_TryGetComponent<SimAssetId>(f, out var id)) continue;

                    pairs.Add((f, id));
                }
            }
            finally
            {
                allFactions.Dispose();
            }

            // Deterministic SimAssetId sort guarantees identical index mapping on every co-op client
            pairs.Sort((a, b) => a.Id.CompareTo(b.Id));

            var result = new List<Entity>(pairs.Count);
            for (int i = 0; i < pairs.Count; i++)
            {
                result.Add(pairs[i].Entity);
            }
            return result;
        }
    }

    /// <summary>
    /// Network-synchronized lockstep handler using the game's already-serialized (and vanilla-empty)
    /// SimPlayerInputRecruitment.PickCatalogueHero input packet.
    /// </summary>
    [HarmonyPatch(typeof(SimPlayerInputRecruitment.PickCatalogueHero), nameof(SimPlayerInputRecruitment.PickCatalogueHero.Execute))]
    internal static class Patch_PickCatalogueHero_Execute
    {
        private static bool Prefix(SimPlayerInputRecruitment.PickCatalogueHero __instance, SimPlayerInput.ExecArgs args)
        {
            if (!FreePickProtocol.TryUnpack(
                    __instance.CatalogueOfferIdx,
                    out int offerBufferIdx,
                    out int heroDetIdx,
                    out int traitDetIdx))
            {
                return true;
            }

            try
            {
                var reader = args.SimWorldReader;
                var writer = args.SimWorldWriter;
                Entity squad = args.Pawn;
                if (reader == null || writer == null || squad == Entity.Null) return false;

                Entity offerGroup = reader.Recruit_GetRecruitmentOfferGroup(squad);
                if (offerGroup == Entity.Null) return false;
                if (reader.Recruit_IsRecruiting(offerGroup)) return false;

                var buffer = writer.Common_GetBuffer<RecruitmentOptionElement>(offerGroup, false);
                if (offerBufferIdx < 0 || offerBufferIdx >= buffer.Length) return false;

                Entity newHeroPrefab = Entity.Null;
                if (heroDetIdx >= 0)
                {
                    var heroes = DeterministicCatalog.GetAllPlayableHeroPrefabs(reader);
                    if (heroDetIdx < heroes.Count)
                    {
                        newHeroPrefab = heroes[heroDetIdx];
                    }
                }

                Entity newTraitFamily = Entity.Null;
                if (traitDetIdx >= 0)
                {
                    var traits = DeterministicCatalog.GetAllTraitFamilies(reader);
                    if (traitDetIdx < traits.Count)
                    {
                        newTraitFamily = traits[traitDetIdx];
                    }
                }

                // Clear WasJustUnlocked across cards so native UI never blocks clicking
                for (int i = 0; i < buffer.Length; i++)
                {
                    ref var item = ref buffer.ElementAt(i);
                    if (item.WasJustUnlocked)
                    {
                        item.WasJustUnlocked = false;
                    }
                }

                ref var opt = ref buffer.ElementAt(offerBufferIdx);
                if (newHeroPrefab != Entity.Null)
                {
                    opt.HeroPrefab = newHeroPrefab;
                }

                Entity traitToSet = newTraitFamily;
                if (traitToSet == Entity.Null)
                {
                    traitToSet = opt.DesiredFaction;
                }
                if (traitToSet == Entity.Null &&
                    opt.HeroPrefab != Entity.Null &&
                    reader.Common_TryGetBuffer<FactionElement>(opt.HeroPrefab, out var heroFactions) &&
                    heroFactions.Length > 0)
                {
                    traitToSet = heroFactions[0].Faction;
                }

                var combos = default(FixedEntityArray4);
                if (traitToSet != Entity.Null)
                {
                    combos.Push(traitToSet);
                }
                opt.FreeFactionCombos = combos;
                opt.DesiredFactionComboIdx = 0;
                opt.WasJustUnlocked = false;

                writer.Recruit_UpdateRecruitmentOffers();

                // Clear TakenByAlly on our explicitly chosen slot so duplicate or teammate-owned heroes can still be picked
                var refreshedBuffer = writer.Common_GetBuffer<RecruitmentOptionElement>(offerGroup, false);
                if (offerBufferIdx < refreshedBuffer.Length)
                {
                    ref var refreshedOpt = ref refreshedBuffer.ElementAt(offerBufferIdx);
                    refreshedOpt.TakenByAlly = Entity.Null;
                    refreshedOpt.SelectedByAlly = Entity.Null;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[EinsteinFreePickMod] PickCatalogueHero lockstep apply error: " + ex.Message);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(WidgetControllerRecruitOptions), "PresentationUpdate")]
    internal static class Patch_RecruitOptions_PresentationUpdate
    {
        private static readonly FieldInfo DisplayingField =
            AccessTools.Field(typeof(WidgetControllerRecruitOptions), "_displayingRecruitement");

        private static readonly FieldInfo LastOfferGroupField =
            AccessTools.Field(typeof(WidgetControllerRecruitOptions), "_lastOfferGroup");

        private static void Postfix(WidgetControllerRecruitOptions __instance)
        {
            try
            {
                var ui = FreePickUI.EnsureInstance();
                if (ui == null || __instance == null) return;

                bool displaying = DisplayingField != null && (bool)DisplayingField.GetValue(__instance);
                Entity offerGroup = LastOfferGroupField != null
                    ? (Entity)LastOfferGroupField.GetValue(__instance)
                    : Entity.Null;

                ui.NotifyPresentationState(displaying, offerGroup);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[EinsteinFreePickMod] PresentationUpdate hook error: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(WidgetControllerRecruitOptions), "UpdateWidgetDatas")]
    internal static class Patch_RecruitOptions_UpdateWidgetDatas
    {
        private static PropertyInfo _lockedProp;
        private static PropertyInfo _wasJustUnlockedProp;
        private static PropertyInfo _hasCompletedUnlockProp;
        private static bool _propsResolved;

        private static void Postfix(object __3)
        {
            try
            {
                var list = __3 as IList;
                if (list == null || list.Count == 0) return;

                for (int i = 0; i < list.Count; i++)
                {
                    object item = list[i];
                    if (item == null) continue;

                    if (!_propsResolved)
                    {
                        Type t = item.GetType();
                        _lockedProp = AccessTools.Property(t, "Locked");
                        _wasJustUnlockedProp = AccessTools.Property(t, "WasJustUnlocked");
                        _hasCompletedUnlockProp = AccessTools.Property(t, "HasCompletedUnlock");
                        _propsResolved = true;
                    }

                    _lockedProp?.SetValue(item, false, null);
                    _wasJustUnlockedProp?.SetValue(item, false, null);
                    _hasCompletedUnlockProp?.SetValue(item, true, null);
                }
            }
            catch
            {
                // Ignore UI reflection issues gracefully
            }
        }
    }

    [HarmonyPatch(typeof(SimWorldWriterMethods), nameof(SimWorldWriterMethods.Common_RecruitHero))]
    internal static class Patch_Common_RecruitHero
    {
        private static void Prefix(
            SimWorldWriterMethods __instance,
            Entity heroPrefab,
            Entity owner,
            out Entity __state)
        {
            __state = Entity.Null;
            try
            {
                var reader = (__instance.World as SimulationGameWorld)?.SimWorldReader;
                if (reader == null || owner == Entity.Null || heroPrefab == Entity.Null) return;

                Entity offerGroup = reader.Recruit_GetRecruitmentOfferGroup(owner);
                Entity desiredFaction = Entity.Null;

                if (offerGroup != Entity.Null &&
                    reader.Common_TryGetBuffer<RecruitmentOptionElement>(offerGroup, out var options))
                {
                    for (int i = 0; i < options.Length; i++)
                    {
                        if (options[i].IsRecruiting)
                        {
                            desiredFaction = options[i].DesiredFaction;
                            break;
                        }
                    }

                    if (desiredFaction == Entity.Null &&
                        reader.Common_TryGetComponent<SelectedRecruitmentOption>(offerGroup, out var sel) &&
                        sel.Index >= 0 && sel.Index < options.Length)
                    {
                        desiredFaction = options[sel.Index].DesiredFaction;
                    }
                }

                if (desiredFaction == Entity.Null) return;

                bool nativelyHasFaction = false;
                if (reader.Common_TryGetBuffer<FactionElement>(heroPrefab, out var heroFactions))
                {
                    for (int i = 0; i < heroFactions.Length; i++)
                    {
                        if (heroFactions[i].Faction == desiredFaction && heroFactions[i].Contribution > 0)
                        {
                            nativelyHasFaction = true;
                            break;
                        }
                    }
                }

                // If player picked a cross-operator trait not natively on heroPrefab, grant it in Postfix
                if (!nativelyHasFaction)
                {
                    __state = desiredFaction;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[EinsteinFreePickMod] Common_RecruitHero Prefix error: " + ex.Message);
            }
        }

        private static void Postfix(
            SimWorldWriterMethods __instance,
            Entity owner,
            Entity __state)
        {
            if (__state == Entity.Null || owner == Entity.Null) return;

            try
            {
                __instance.Common_AddBonusFactionContributionOnSquad(owner, __state);
                var createdPassives = new NativeList<Entity>(Allocator.Temp);
                try
                {
                    __instance.Common_UpdateFactions(owner, createdPassives);
                    for (int i = 0; i < createdPassives.Length; i++)
                    {
                        __instance.Common_ExecuteSpecialActionsOnAcquire(createdPassives[i]);
                    }
                }
                finally
                {
                    createdPassives.Dispose();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[EinsteinFreePickMod] Common_RecruitHero Postfix error: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(SimPlayerInputRecruitment.ActivateCombo), nameof(SimPlayerInputRecruitment.ActivateCombo.Execute))]
    internal static class Patch_ActivateCombo_Execute
    {
        private static bool Prefix(SimPlayerInputRecruitment.ActivateCombo __instance, SimPlayerInput.ExecArgs args)
        {
            try
            {
                Entity pawn = args.Pawn;
                Entity offerGroup = args.SimWorldReader.Recruit_GetRecruitmentOfferGroup(pawn);
                if (offerGroup == Entity.Null) return true;

                if (!args.SimWorldReader.Common_TryGetBuffer<RecruitmentOptionElement>(offerGroup, out _))
                    return true;

                var buffer = args.SimWorldWriter.Common_GetBuffer<RecruitmentOptionElement>(offerGroup, false);
                if (__instance.OfferIndex < 0 || __instance.OfferIndex >= buffer.Length)
                    return true;

                ref var elem = ref buffer.ElementAt(__instance.OfferIndex);
                if (elem.IsRecruiting) return false;
                if (__instance.ComboIndex >= 0 && __instance.ComboIndex < elem.FreeFactionCombos.Count)
                {
                    elem.DesiredFactionComboIdx = __instance.ComboIndex;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    public sealed class FreePickUI : MonoBehaviour
    {
        private sealed class HeroEntry
        {
            public int DetIndex;
            public Entity Prefab;
            public string Name;
            public bool IsUnlocked;
            public readonly HashSet<Entity> NativeTraits = new HashSet<Entity>();
            public readonly List<Entity> NativeTraitList = new List<Entity>();
        }

        private sealed class TraitEntry
        {
            public int DetIndex;
            public Entity FactionFamily;
            public string Name;
            public string Description;
        }

        private static FreePickUI _instance;
        private static readonly Regex RichTagCleaner =
            new Regex(@"<(?:sprite|style|link|nobr|/nobr|/link|/style)[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private bool _uiReportedDisplaying;
        private Entity _lastSeenOfferGroup;
        private bool _collapsed;
        private bool _onlyNativeTraits;
        private int _selectedSlotOrdinal; // 0, 1, 2 among normal offers
        private string _searchText = "";

        private Rect _windowRect = new Rect(22f, 20f, 720f, 495f);
        private Vector2 _heroScroll;
        private Vector2 _traitScroll;

        private readonly List<HeroEntry> _heroes = new List<HeroEntry>();
        private readonly List<TraitEntry> _traits = new List<TraitEntry>();
        private readonly Dictionary<Entity, int> _traitToDetIdx = new Dictionary<Entity, int>();
        private readonly HashSet<Entity> _squadHeroPrefabs = new HashSet<Entity>();
        private uint _cachedWorldVersion = uint.MaxValue;

        // UI Theme Resources
        private Font _cjkFont;
        private bool _stylesReady;
        private Texture2D _winBgTex;
        private Texture2D _panelBgTex;
        private Texture2D _footerBgTex;
        private Texture2D _inputBgTex;
        private Texture2D _btnTex;
        private Texture2D _btnHoverTex;
        private Texture2D _btnActiveTex;
        private Texture2D _btnRecruitTex;
        private Texture2D _btnRecruitHoverTex;
        private Texture2D _btnGhostTex;
        private Texture2D _btnGhostHoverTex;
        private UnityEngine.UI.Image _gameCursorImage;
        private float _nextCursorSearch;

        private GUIStyle _windowStyle;
        private GUIStyle _panelStyle;
        private GUIStyle _footerBoxStyle;
        private GUIStyle _titleLabelStyle;
        private GUIStyle _sectionTitleStyle;
        private GUIStyle _subLabelStyle;
        private GUIStyle _summaryLabelStyle;
        private GUIStyle _itemBtnStyle;
        private GUIStyle _itemBtnSelectedStyle;
        private GUIStyle _slotBtnStyle;
        private GUIStyle _slotBtnSelectedStyle;
        private GUIStyle _recruitBtnStyle;
        private GUIStyle _ghostBtnStyle;
        private GUIStyle _textFieldStyle;

        public static FreePickUI EnsureInstance()
        {
            if (_instance != null) return _instance;

            var go = new GameObject("EinsteinFreePickMod_Controller");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<FreePickUI>();
            return _instance;
        }

        public void NotifyPresentationState(bool displaying, Entity offerGroup)
        {
            _uiReportedDisplaying = displaying;
            if (offerGroup != Entity.Null && offerGroup != _lastSeenOfferGroup)
            {
                _lastSeenOfferGroup = offerGroup;
                _collapsed = false;
                _selectedSlotOrdinal = 0;
                _heroes.Clear();
                _traits.Clear();
                _traitToDetIdx.Clear();
            }
        }

        private void Update()
        {
            try
            {
                if (Keyboard.current != null && Keyboard.current.f2Key.wasPressedThisFrame)
                {
                    _collapsed = !_collapsed;
                }
            }
            catch
            {
                // Ignore if InputSystem keyboard not active
            }
        }

        private static bool TryGetSimContext(
            out SimulationWorldSystem simSys,
            out SimulationGameWorld simGameWorld,
            out SimWorldReader reader,
            out Entity localPlayer,
            out Entity localSquad,
            out Entity offerGroup)
        {
            simSys = null;
            simGameWorld = null;
            reader = null;
            localPlayer = Entity.Null;
            localSquad = Entity.Null;
            offerGroup = Entity.Null;

            ref var cache = ref GamePresentationCache.Instance;
            if (!cache.Ready || !cache.InMatch) return false;

            localPlayer = cache.LocalPlayer;
            localSquad = cache.LocalSquad;
            if (localSquad == Entity.Null) return false;

            simSys = PresentationHelpers.GetPresentationWorldSystem<SimulationWorldSystem>();
            if (simSys == null) return false;

            reader = PresentationHelpers.GetSimWorldReader();
            if (reader == null) return false;

            simGameWorld = reader.World as SimulationGameWorld;
            if (simGameWorld == null || !simGameWorld.IsCreated) return false;

            if (!reader.Recruit_IsRecruitmentAvailable(localSquad, out offerGroup) || offerGroup == Entity.Null)
                return false;

            if (reader.Recruit_IsRecruiting(offerGroup))
                return false;

            return true;
        }

        private void EnsureCatalogLoaded(SimulationWorldSystem simSys, SimulationGameWorld world, SimWorldReader reader, Entity player, Entity squad)
        {
            if (_heroes.Count > 0 && _traits.Count > 0 && _cachedWorldVersion == simSys.ReplaceVersion)
            {
                RefreshSquadHeroSet(reader);
                return;
            }

            _cachedWorldVersion = simSys.ReplaceVersion;
            _heroes.Clear();
            _traits.Clear();
            _traitToDetIdx.Clear();

            List<Entity> detHeroes = DeterministicCatalog.GetAllPlayableHeroPrefabs(reader);
            for (int i = 0; i < detHeroes.Count; i++)
            {
                Entity heroPrefab = detHeroes[i];
                string name = GetEntityDisplayName(world, reader, heroPrefab, out _);
                if (string.IsNullOrWhiteSpace(name)) continue;

                bool unlocked = player == Entity.Null || reader.Common_IsHeroUnlocked(player, heroPrefab);
                var entry = new HeroEntry
                {
                    DetIndex = i,
                    Prefab = heroPrefab,
                    Name = name,
                    IsUnlocked = unlocked
                };

                if (reader.Common_TryGetBuffer<FactionElement>(heroPrefab, out var factions))
                {
                    for (int j = 0; j < factions.Length; j++)
                    {
                        Entity f = factions[j].Faction;
                        if (f != Entity.Null && entry.NativeTraits.Add(f))
                        {
                            entry.NativeTraitList.Add(f);
                        }
                    }
                }

                _heroes.Add(entry);
            }

            List<Entity> detTraits = DeterministicCatalog.GetAllTraitFamilies(reader);
            for (int i = 0; i < detTraits.Count; i++)
            {
                Entity factionFamily = detTraits[i];
                _traitToDetIdx[factionFamily] = i;

                if (player != Entity.Null)
                {
                    var avail = reader.Common_GetContentAvailabilityForPlayer(factionFamily, player, false);
                    if ((int)avail == 2) continue;
                }

                string name = GetEntityDisplayName(world, reader, factionFamily, out string desc);
                if (string.IsNullOrWhiteSpace(name)) continue;

                _traits.Add(new TraitEntry
                {
                    DetIndex = i,
                    FactionFamily = factionFamily,
                    Name = name,
                    Description = desc ?? ""
                });
            }

            RefreshSquadHeroSet(reader);
        }

        private void RefreshSquadHeroSet(SimWorldReader reader)
        {
            _squadHeroPrefabs.Clear();
            var list = new NativeList<Entity>(Allocator.Temp);
            try
            {
                reader.Recruit_GetAlreadyRecruitedHeroPrefabs(list);
                for (int i = 0; i < list.Length; i++)
                {
                    if (list[i] != Entity.Null)
                        _squadHeroPrefabs.Add(list[i]);
                }
            }
            catch
            {
                // Ignore
            }
            finally
            {
                list.Dispose();
            }
        }

        private static string CleanText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string cleaned = RichTagCleaner.Replace(raw, "");
            cleaned = Regex.Replace(cleaned, @"<[^>]+>", "");
            return cleaned.Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string GetEntityDisplayName(SimulationGameWorld world, SimWorldReader reader, Entity entity, out string description)
        {
            description = "";
            try
            {
                UIDescription ui = PresentationHelpers.FindSimAssetPrefab<UIDescription>(entity, false);
                if (ui == null || ui.Name.IsEmpty)
                {
                    ui = PresentationHelpers.FindUIDescriptableFromEntity(entity, false);
                }

                if ((ui == null || ui.Name.IsEmpty) &&
                    reader.Common_TryGetBuffer<FactionStepElement>(entity, out var steps) &&
                    !steps.IsEmpty)
                {
                    Entity firstStep = steps[0].FactionStep;
                    if (firstStep != Entity.Null)
                    {
                        ui = PresentationHelpers.FindSimAssetPrefab<UIDescription>(firstStep, false)
                             ?? PresentationHelpers.FindUIDescriptableFromEntity(firstStep, false);
                    }
                }

                if (ui != null && !ui.Name.IsEmpty)
                {
                    if (!ui.Description.IsEmpty)
                        description = CleanText(ui.Description.ToString());
                    return CleanText(ui.Name.ToString());
                }

                string debugName = world.EntityManager.GetName(entity);
                if (!string.IsNullOrWhiteSpace(debugName))
                    return debugName;
            }
            catch
            {
                // Fallback below
            }
            return "";
        }

        private static string GetTraitTierRichLabel(SimWorldReader reader, Entity squad, Entity factionFamily)
        {
            try
            {
                Entity nextStep = reader.Common_GetSquadNextFactionStepInFamily(squad, factionFamily);
                if (nextStep != Entity.Null && reader.Common_TryGetComponent<ItemEvolutionIndex>(nextStep, out var evo))
                {
                    int idx = (int)evo;
                    switch (idx)
                    {
                        case 0: return "<color=#7DD3FC>[新 Lv.I]</color>";
                        case 1: return "<color=#6EE7B7>[升→Lv.II]</color>";
                        case 2: return "<color=#34D399>[升→Lv.III]</color>";
                        case 3: return "<color=#FBBF24>[升→Lv.IV]</color>";
                        case 4: return "<color=#F472B6>[升→Lv.V]</color>";
                        default: return $"<color=#6EE7B7>[Lv.{idx + 1}]</color>";
                    }
                }
            }
            catch
            {
                // Ignore
            }
            return "";
        }

        private static List<int> GetNormalOfferBufferIndices(DynamicBuffer<RecruitmentOptionElement> options)
        {
            var indices = new List<int>(4);
            for (int i = 0; i < options.Length; i++)
            {
                if (options[i].IsNormalOffer)
                {
                    indices.Add(i);
                }
            }
            return indices;
        }

        private static void SubmitOfferModification(int bufferIndex, int heroDetIdx, int traitDetIdx)
        {
            int payload = FreePickProtocol.Pack(bufferIndex, heroDetIdx, traitDetIdx);
            PresentationHelpers.SubmitInput(new SimPlayerInputRecruitment.PickCatalogueHero
            {
                CatalogueOfferIdx = payload
            }, false);
        }

        /// <summary>
        /// Generates a crisp 9-sliceable rounded rectangle texture with a 1px border and subtle vertical gradient.
        /// </summary>
        private static Texture2D MakeRoundedTex(Color fillTop, Color fillBottom, Color border, int radius = 5)
        {
            const int size = 20;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;

            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float t = (float)y / (size - 1);
                Color fill = Color.Lerp(fillBottom, fillTop, t);

                for (int x = 0; x < size; x++)
                {
                    int dx = 0;
                    int dy = 0;
                    if (x < radius) dx = radius - x;
                    else if (x >= size - radius) dx = x - (size - radius - 1);
                    if (y < radius) dy = radius - y;
                    else if (y >= size - radius) dy = y - (size - radius - 1);

                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    Color c;
                    if (dist > radius + 0.35f)
                    {
                        c = new Color(0f, 0f, 0f, 0f);
                    }
                    else if (dist > radius - 1.15f || x == 0 || y == 0 || x == size - 1 || y == size - 1)
                    {
                        float alpha = dist > radius - 0.35f
                            ? Mathf.Clamp01(radius + 0.35f - dist) * border.a
                            : border.a;
                        c = new Color(border.r, border.g, border.b, alpha);
                    }
                    else
                    {
                        c = fill;
                    }

                    pixels[y * size + x] = c;
                }
            }

            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        private void EnsureStyles()
        {
            if (_stylesReady && _winBgTex != null) return;

            _cjkFont = Font.CreateDynamicFontFromOSFont(
                new[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "SimSun" }, 14);

            // Sci-fi Blueprint / Lab Palette
            _winBgTex = MakeRoundedTex(
                new Color(0.09f, 0.12f, 0.18f, 0.96f),
                new Color(0.06f, 0.08f, 0.13f, 0.97f),
                new Color(0.28f, 0.45f, 0.68f, 0.95f), 6);

            _panelBgTex = MakeRoundedTex(
                new Color(0.11f, 0.15f, 0.22f, 0.92f),
                new Color(0.09f, 0.12f, 0.18f, 0.94f),
                new Color(0.20f, 0.29f, 0.42f, 0.85f), 5);

            _footerBgTex = MakeRoundedTex(
                new Color(0.10f, 0.15f, 0.21f, 0.95f),
                new Color(0.08f, 0.11f, 0.17f, 0.95f),
                new Color(0.24f, 0.39f, 0.56f, 0.85f), 5);

            _inputBgTex = MakeRoundedTex(
                new Color(0.06f, 0.08f, 0.12f, 0.98f),
                new Color(0.07f, 0.10f, 0.15f, 0.98f),
                new Color(0.25f, 0.37f, 0.54f, 0.90f), 4);

            _btnTex = MakeRoundedTex(
                new Color(0.16f, 0.21f, 0.29f, 0.95f),
                new Color(0.13f, 0.17f, 0.24f, 0.95f),
                new Color(0.24f, 0.33f, 0.46f, 0.85f), 4);

            _btnHoverTex = MakeRoundedTex(
                new Color(0.22f, 0.30f, 0.42f, 0.98f),
                new Color(0.17f, 0.24f, 0.35f, 0.98f),
                new Color(0.40f, 0.62f, 0.88f, 0.95f), 4);

            _btnActiveTex = MakeRoundedTex(
                new Color(0.12f, 0.42f, 0.60f, 0.98f),
                new Color(0.08f, 0.30f, 0.46f, 0.98f),
                new Color(0.35f, 0.82f, 0.98f, 1.00f), 4);

            _btnRecruitTex = MakeRoundedTex(
                new Color(0.12f, 0.54f, 0.34f, 0.98f),
                new Color(0.08f, 0.40f, 0.25f, 0.98f),
                new Color(0.28f, 0.85f, 0.56f, 1.00f), 5);

            _btnRecruitHoverTex = MakeRoundedTex(
                new Color(0.16f, 0.64f, 0.40f, 1.00f),
                new Color(0.11f, 0.48f, 0.30f, 1.00f),
                new Color(0.45f, 0.95f, 0.68f, 1.00f), 5);

            _btnGhostTex = MakeRoundedTex(
                new Color(0.14f, 0.18f, 0.25f, 0.90f),
                new Color(0.11f, 0.14f, 0.20f, 0.90f),
                new Color(0.26f, 0.34f, 0.46f, 0.85f), 4);

            _btnGhostHoverTex = MakeRoundedTex(
                new Color(0.22f, 0.28f, 0.38f, 0.95f),
                new Color(0.17f, 0.22f, 0.31f, 0.95f),
                new Color(0.42f, 0.56f, 0.74f, 0.95f), 4);

            var slice6 = new RectOffset(7, 7, 7, 7);
            var slice5 = new RectOffset(6, 6, 6, 6);

            _windowStyle = new GUIStyle(GUI.skin.window)
            {
                font = _cjkFont,
                fontSize = 14,
                fontStyle = FontStyle.Bold,
                richText = true,
                border = slice6,
                padding = new RectOffset(12, 12, 12, 12)
            };
            _windowStyle.normal.background = _winBgTex;
            _windowStyle.onNormal.background = _winBgTex;
            _windowStyle.normal.textColor = new Color(0.98f, 0.86f, 0.40f);
            _windowStyle.onNormal.textColor = new Color(0.98f, 0.86f, 0.40f);

            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                font = _cjkFont,
                fontSize = 13,
                border = slice5,
                padding = new RectOffset(8, 8, 8, 8)
            };
            _panelStyle.normal.background = _panelBgTex;
            _panelStyle.normal.textColor = Color.white;

            _footerBoxStyle = new GUIStyle(_panelStyle)
            {
                padding = new RectOffset(10, 10, 7, 7)
            };
            _footerBoxStyle.normal.background = _footerBgTex;

            _titleLabelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                richText = true,
                alignment = TextAnchor.MiddleLeft
            };
            _titleLabelStyle.normal.textColor = new Color(0.98f, 0.88f, 0.45f);

            _sectionTitleStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                richText = true,
                padding = new RectOffset(2, 2, 0, 4)
            };
            _sectionTitleStyle.normal.textColor = new Color(0.75f, 0.88f, 1.00f);

            _subLabelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 12,
                richText = true,
                alignment = TextAnchor.MiddleLeft
            };
            _subLabelStyle.normal.textColor = new Color(0.78f, 0.84f, 0.92f);

            _summaryLabelStyle = new GUIStyle(_subLabelStyle)
            {
                fontSize = 13,
                wordWrap = false
            };
            _summaryLabelStyle.normal.textColor = new Color(0.92f, 0.95f, 1.00f);

            _itemBtnStyle = new GUIStyle(GUI.skin.button)
            {
                font = _cjkFont,
                fontSize = 13,
                richText = true,
                border = slice5,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(10, 10, 5, 5),
                margin = new RectOffset(2, 2, 3, 3)
            };
            _itemBtnStyle.normal.background = _btnTex;
            _itemBtnStyle.hover.background = _btnHoverTex;
            _itemBtnStyle.active.background = _btnActiveTex;
            _itemBtnStyle.normal.textColor = new Color(0.92f, 0.95f, 0.99f);
            _itemBtnStyle.hover.textColor = Color.white;
            _itemBtnStyle.active.textColor = Color.white;

            _itemBtnSelectedStyle = new GUIStyle(_itemBtnStyle)
            {
                fontStyle = FontStyle.Bold
            };
            _itemBtnSelectedStyle.normal.background = _btnActiveTex;
            _itemBtnSelectedStyle.hover.background = _btnActiveTex;
            _itemBtnSelectedStyle.normal.textColor = new Color(1.00f, 0.95f, 0.62f);

            _slotBtnStyle = new GUIStyle(_itemBtnStyle)
            {
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(8, 8, 4, 4)
            };
            _slotBtnSelectedStyle = new GUIStyle(_itemBtnSelectedStyle)
            {
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(8, 8, 4, 4)
            };

            _ghostBtnStyle = new GUIStyle(_slotBtnStyle)
            {
                fontSize = 12
            };
            _ghostBtnStyle.normal.background = _btnGhostTex;
            _ghostBtnStyle.hover.background = _btnGhostHoverTex;
            _ghostBtnStyle.normal.textColor = new Color(0.84f, 0.90f, 0.98f);

            _recruitBtnStyle = new GUIStyle(_slotBtnSelectedStyle)
            {
                fontSize = 14
            };
            _recruitBtnStyle.normal.background = _btnRecruitTex;
            _recruitBtnStyle.hover.background = _btnRecruitHoverTex;
            _recruitBtnStyle.active.background = _btnRecruitTex;
            _recruitBtnStyle.normal.textColor = Color.white;
            _recruitBtnStyle.hover.textColor = Color.white;

            _textFieldStyle = new GUIStyle(GUI.skin.textField)
            {
                font = _cjkFont,
                fontSize = 13,
                border = slice5,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(8, 8, 4, 4)
            };
            _textFieldStyle.normal.background = _inputBgTex;
            _textFieldStyle.focused.background = _inputBgTex;
            _textFieldStyle.hover.background = _inputBgTex;
            _textFieldStyle.normal.textColor = Color.white;
            _textFieldStyle.focused.textColor = Color.white;

            _stylesReady = true;
        }

        private void OnGUI()
        {
            if (!TryGetSimContext(
                    out var simSys,
                    out var simWorld,
                    out var reader,
                    out var localPlayer,
                    out var localSquad,
                    out var offerGroup))
            {
                return;
            }

            if (!_uiReportedDisplaying && offerGroup == Entity.Null)
                return;

            EnsureStyles();
            EnsureCatalogLoaded(simSys, simWorld, reader, localPlayer, localSquad);

            if (_collapsed)
            {
                var miniRect = new Rect(_windowRect.x, _windowRect.y, 280f, 38f);
                if (GUI.Button(miniRect, "⚡ 自由选干员 & 特质  [点击或 F2 展开]", _recruitBtnStyle))
                {
                    _collapsed = false;
                }
                DrawPanelCursor(miniRect);
                return;
            }

            _windowRect.x = Mathf.Clamp(_windowRect.x, 0f, Mathf.Max(0f, Screen.width - _windowRect.width));
            _windowRect.y = Mathf.Clamp(_windowRect.y, 0f, Mathf.Max(0f, Screen.height - _windowRect.height));

            _windowRect = GUI.Window(
                19050514,
                _windowRect,
                id =>
                {
                    DrawWindowContents(reader, localSquad, offerGroup);
                    DrawPanelCursor(new Rect(0f, 0f, _windowRect.width, _windowRect.height));
                },
                "",
                _windowStyle);
        }

        private void DrawPanelCursor(Rect bounds)
        {
            var current = Event.current;
            if (current == null || current.type != EventType.Repaint || !bounds.Contains(current.mousePosition))
                return;

            if ((_gameCursorImage == null || !_gameCursorImage.isActiveAndEnabled) &&
                Time.unscaledTime >= _nextCursorSearch)
            {
                _nextCursorSearch = Time.unscaledTime + 1f;
                _gameCursorImage = null;
                foreach (var image in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.Image>())
                {
                    if (image.isActiveAndEnabled && image.sprite != null &&
                        image.sprite.name.StartsWith("TEX_Cursor", StringComparison.Ordinal))
                    {
                        _gameCursorImage = image;
                        break;
                    }
                }
            }
            if (_gameCursorImage == null || !_gameCursorImage.isActiveAndEnabled ||
                _gameCursorImage.sprite == null)
                return;

            var sprite = _gameCursorImage.sprite;
            var corners = new Vector3[4];
            _gameCursorImage.rectTransform.GetWorldCorners(corners);
            var canvas = _gameCursorImage.canvas;
            Camera camera = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay
                ? canvas.worldCamera : null;
            Vector2 bottomLeft = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
            Vector2 topRight = RectTransformUtility.WorldToScreenPoint(camera, corners[2]);
            float offsetX = _collapsed ? 0f : _windowRect.x;
            float offsetY = _collapsed ? 0f : _windowRect.y;
            var screenRect = new Rect(bottomLeft.x - offsetX, Screen.height - topRight.y - offsetY,
                topRight.x - bottomLeft.x, topRight.y - bottomLeft.y);
            var texRect = sprite.rect;
            var texture = sprite.texture;
            var uv = new Rect(texRect.x / texture.width, texRect.y / texture.height,
                texRect.width / texture.width, texRect.height / texture.height);
            GUI.DrawTextureWithTexCoords(screenRect, texture, uv);
        }

        private void DrawWindowContents(
            SimWorldReader reader,
            Entity localSquad,
            Entity offerGroup)
        {
            // Custom polished title bar (draggable)
            GUILayout.BeginHorizontal();
            GUILayout.Label("⚡ 备战吧！爱因斯坦  <color=#7DD3FC>自由选干员 & 特质</color>", _titleLabelStyle, GUILayout.Height(26f));
            GUILayout.FlexibleSpace();
            GUILayout.Label("<color=#94A3B8>单机 / 联机帧同步</color>", _subLabelStyle, GUILayout.Height(26f));
            GUILayout.Space(8f);
            if (GUILayout.Button("收起 (F2)", _ghostBtnStyle, GUILayout.Width(76f), GUILayout.Height(26f)))
            {
                _collapsed = true;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            if (!reader.Common_TryGetBuffer<RecruitmentOptionElement>(offerGroup, out var roOptions))
            {
                GUI.DragWindow(new Rect(0f, 0f, 10000f, 36f));
                return;
            }

            List<int> normalIndices = GetNormalOfferBufferIndices(roOptions);
            if (normalIndices.Count == 0)
            {
                GUILayout.Label("当前无可用招募卡槽", _sectionTitleStyle);
                GUI.DragWindow(new Rect(0f, 0f, 10000f, 36f));
                return;
            }

            if (_selectedSlotOrdinal >= normalIndices.Count)
                _selectedSlotOrdinal = 0;

            int activeBufferIdx = normalIndices[_selectedSlotOrdinal];
            RecruitmentOptionElement currentOpt = roOptions[activeBufferIdx];
            Entity currentHero = currentOpt.HeroPrefab;
            Entity currentTrait = currentOpt.DesiredFaction;

            // Card slot tabs
            GUILayout.BeginHorizontal();
            GUILayout.Label("编辑卡位", _subLabelStyle, GUILayout.Width(58f), GUILayout.Height(28f));
            for (int s = 0; s < normalIndices.Count; s++)
            {
                var sOpt = roOptions[normalIndices[s]];
                string heroShort = FindHeroName(sOpt.HeroPrefab);
                string label = $"卡位 {s + 1} · {heroShort}";
                bool isSel = s == _selectedSlotOrdinal;
                if (GUILayout.Button(label, isSel ? _slotBtnSelectedStyle : _slotBtnStyle, GUILayout.Height(28f)))
                {
                    _selectedSlotOrdinal = s;
                    activeBufferIdx = normalIndices[s];
                    currentOpt = roOptions[activeBufferIdx];
                    currentHero = currentOpt.HeroPrefab;
                    currentTrait = currentOpt.DesiredFaction;
                }
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            // Search + quick filter bar
            GUILayout.BeginHorizontal();
            GUILayout.Label("快速搜索", _subLabelStyle, GUILayout.Width(58f), GUILayout.Height(26f));
            _searchText = GUILayout.TextField(_searchText ?? "", _textFieldStyle, GUILayout.Height(26f));
            if (!string.IsNullOrEmpty(_searchText) &&
                GUILayout.Button("清空", _ghostBtnStyle, GUILayout.Width(50f), GUILayout.Height(26f)))
            {
                _searchText = "";
            }
            GUILayout.Space(6f);
            string filterModeText = _onlyNativeTraits ? "★ 仅看自带特质" : "查看全部特质";
            if (GUILayout.Button(filterModeText, _onlyNativeTraits ? _slotBtnSelectedStyle : _ghostBtnStyle, GUILayout.Width(116f), GUILayout.Height(26f)))
            {
                _onlyNativeTraits = !_onlyNativeTraits;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            string filter = (_searchText ?? "").Trim();

            // Main two-column area
            GUILayout.BeginHorizontal();

            // Left Column: All Operators
            GUILayout.BeginVertical(_panelStyle, GUILayout.Width(310f), GUILayout.ExpandHeight(true));
            GUILayout.Label($"1. 选择任意干员  <color=#94A3B8>(共 {_heroes.Count} 位)</color>", _sectionTitleStyle);
            _heroScroll = GUILayout.BeginScrollView(_heroScroll);
            HeroEntry activeHeroEntry = null;
            for (int i = 0; i < _heroes.Count; i++)
            {
                var h = _heroes[i];
                if (h.Prefab == currentHero) activeHeroEntry = h;

                if (!string.IsNullOrEmpty(filter) &&
                    h.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                bool selected = h.Prefab == currentHero;
                string suffix = "";
                if (_squadHeroPrefabs.Contains(h.Prefab)) suffix += " <color=#FBBF24>[已在队]</color>";
                if (!h.IsUnlocked) suffix += " <color=#C4B5FD>[未解锁]</color>";

                string prefix = selected ? "▶ " : "   ";
                string btnText = prefix + h.Name + suffix;
                if (GUILayout.Button(btnText, selected ? _itemBtnSelectedStyle : _itemBtnStyle, GUILayout.Height(30f)))
                {
                    int traitIdx = -1;
                    if (currentTrait != Entity.Null && _traitToDetIdx.TryGetValue(currentTrait, out int curTIdx))
                    {
                        traitIdx = curTIdx;
                    }
                    else if (h.NativeTraitList.Count > 0 && _traitToDetIdx.TryGetValue(h.NativeTraitList[0], out int firstTIdx))
                    {
                        traitIdx = firstTIdx;
                    }
                    SubmitOfferModification(activeBufferIdx, h.DetIndex, traitIdx);
                }
            }
            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            GUILayout.Space(8f);

            // Right Column: All Traits
            GUILayout.BeginVertical(_panelStyle, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
            GUILayout.Label($"2. 选择任意特质  <color=#94A3B8>(共 {_traits.Count} 种 · <color=#FFD166>★自带</color>优先)</color>", _sectionTitleStyle);
            _traitScroll = GUILayout.BeginScrollView(_traitScroll);

            int maxPass = _onlyNativeTraits ? 1 : 2;
            for (int pass = 0; pass < maxPass; pass++)
            {
                for (int i = 0; i < _traits.Count; i++)
                {
                    var tr = _traits[i];
                    bool isNative = activeHeroEntry != null && activeHeroEntry.NativeTraits.Contains(tr.FactionFamily);
                    if (pass == 0 && !isNative) continue;
                    if (pass == 1 && isNative) continue;

                    if (!string.IsNullOrEmpty(filter) &&
                        tr.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        tr.Description.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    bool selected = tr.FactionFamily == currentTrait;
                    string tier = GetTraitTierRichLabel(reader, localSquad, tr.FactionFamily);
                    string badge = isNative ? "<color=#FFD166>★自带</color> " : "";
                    string tierTag = string.IsNullOrEmpty(tier) ? "" : " " + tier;
                    string prefix = selected ? "▶ " : "   ";
                    string btnText = $"{prefix}{badge}{tr.Name}{tierTag}";

                    if (GUILayout.Button(btnText, selected ? _itemBtnSelectedStyle : _itemBtnStyle, GUILayout.Height(30f)))
                    {
                        SubmitOfferModification(activeBufferIdx, -1, tr.DetIndex);
                    }
                }
            }

            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            // Footer summary card + Recruit CTA
            GUILayout.BeginHorizontal(_footerBoxStyle);
            string chosenHeroName = FindHeroName(currentHero);
            string chosenTraitName = FindTraitName(currentTrait);
            GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
            GUILayout.Label(
                $"卡位 {_selectedSlotOrdinal + 1} 当前搭配：<color=#FFE885><b>{chosenHeroName}</b></color>  +  <color=#7DD3FC><b>{chosenTraitName}</b></color>",
                _summaryLabelStyle);
            GUILayout.Label(
                "<color=#94A3B8>提示：点击下方游戏原版卡牌可查看完整武器/技能详情，确认后点原版卡牌或右侧按钮即可招募</color>",
                _subLabelStyle);
            GUILayout.EndVertical();

            GUILayout.Space(8f);
            if (GUILayout.Button($"✔ 立即招募卡位 {_selectedSlotOrdinal + 1}", _recruitBtnStyle, GUILayout.Width(168f), GUILayout.Height(38f)))
            {
                PresentationHelpers.SubmitInput(new SimPlayerInputRecruitment.SelectOffer
                {
                    OfferIndex = activeBufferIdx
                }, false);
                PresentationHelpers.SubmitInput(new SimPlayerInputRecruitment.ReadyToRecruit(), false);
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0f, 0f, 10000f, 36f));
        }

        private string FindHeroName(Entity heroPrefab)
        {
            if (heroPrefab == Entity.Null) return "无";
            for (int i = 0; i < _heroes.Count; i++)
            {
                if (_heroes[i].Prefab == heroPrefab) return _heroes[i].Name;
            }
            return "干员";
        }

        private string FindTraitName(Entity factionFamily)
        {
            if (factionFamily == Entity.Null) return "无特质";
            for (int i = 0; i < _traits.Count; i++)
            {
                if (_traits[i].FactionFamily == factionFamily) return _traits[i].Name;
            }
            return "特质";
        }
    }
}
