using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using JetBrains.Annotations;
using ServerSync;
using UnityEngine;
using UnityEngine.Windows;


namespace AreaRepair;

[BepInPlugin(ModGUID, ModName, ModVersion)]
public class AreaRepairPlugin : BaseUnityPlugin
{

    internal const string ModName = "AreaRepair";
    internal const string ModVersion = "1.0.6";
    internal const string Author = "aruberuto";
    private const string ModGUID = Author + "." + ModName;
    private static string ConfigFileName = $"{ModGUID}.cfg";
    private static string ConfigFileFullPath = Paths.ConfigPath + Path.DirectorySeparatorChar + ConfigFileName;
    internal static string ConnectionError = "";
    private readonly Harmony _harmony = new(ModGUID);
    public static readonly ManualLogSource AreaRepairLogger = BepInEx.Logging.Logger.CreateLogSource(ModName);
    private static readonly ConfigSync ConfigSync = new(ModGUID) { DisplayName = ModName, CurrentVersion = ModVersion, MinimumRequiredVersion = ModVersion };

    public enum Toggle
    {
        On = 1,
        Off = 0
    }

    public void Awake()
    {
        _serverConfigLocked = config("1 - General", "Lock Configuration", Toggle.On, "If on, the configuration is locked and can be changed by server admins only.");
        _ = ConfigSync.AddLockingConfigEntry(_serverConfigLocked);
        areaRepairRadius = config("2 - RepairArea", "Area Repair Radius", 7.5f, new ConfigDescription("Area Repair Radius for build pieces.", new AcceptableValueRange<float>(0.0f, 100f)));

        Assembly assembly = Assembly.GetExecutingAssembly();
        _harmony.PatchAll(assembly);
    }

    private void OnDestroy()
    {
        Config.Save();
    }

    #region ConfigOptions

    private static ConfigEntry<Toggle> _serverConfigLocked = null!;
    public static ConfigEntry<float> areaRepairRadius = null!;

    private ConfigEntry<T> config<T>(string group, string name, T value, ConfigDescription description, bool synchronizedSetting = true)
    {
        ConfigDescription extendedDescription = new(description.Description + (synchronizedSetting ? " [Synced with Server]" : " [Not Synced with Server]"), description.AcceptableValues, description.Tags);
        ConfigEntry<T> configEntry = Config.Bind(group, name, value, extendedDescription);
        //var configEntry = Config.Bind(group, name, value, description);

        SyncedConfigEntry<T> syncedConfigEntry = ConfigSync.AddConfigEntry(configEntry);
        syncedConfigEntry.SynchronizedConfig = synchronizedSetting;

        return configEntry;
    }

    private ConfigEntry<T> config<T>(string group, string name, T value, string description, bool synchronizedSetting = true)
    {
        return config(group, name, value, new ConfigDescription(description), synchronizedSetting);
    }

    private class ConfigurationManagerAttributes
    {
        [UsedImplicitly] public int? Order = null!;
        [UsedImplicitly] public bool? Browsable = null!;
        [UsedImplicitly] public string? Category = null!;
        [UsedImplicitly] public Action<ConfigEntryBase>? CustomDrawer = null!;
    }

    class AcceptableShortcuts : AcceptableValueBase
    {
        public AcceptableShortcuts() : base(typeof(KeyboardShortcut))
        {
        }

        public override object Clamp(object value) => value;
        public override bool IsValid(object value) => true;

        public override string ToDescriptionString() => $"# Acceptable values: {string.Join(", ", UnityInput.Current.SupportedKeyCodes)}";
    }

    #endregion

    [HarmonyPatch]
    public static class AreaRepairPatch
    {
        private static int m_repair_count;
        private static int m_noneed_count;
        private static int m_missingstation_count;
        private static Piece s_currentRepairPiece;
        private static bool s_currentRepairPieceMissingStationCounted;
        private static int s_areaRepairDepth = 0;
        private static bool InAreaRepair => s_areaRepairDepth > 0;

        private static bool IsMissingCraftingStation(Player instance, Piece piece)
        {
            return piece != null && (!instance.m_noPlacementCost && piece.m_craftingStation != null && !CraftingStation.HaveBuildStationInRange(piece.m_craftingStation.m_name, instance.transform.position) && !ZoneSystem.instance.GetGlobalKey(GlobalKeys.NoWorkbench));
        }

        [HarmonyPatch(typeof(Player), nameof(Player.UpdatePlacement))]
        public static class Player_UpdatePlacement_Transpiler
        {
            private static MethodInfo method_Player_Repair = AccessTools.Method(typeof(Player), nameof(Player.Repair));
            private static AccessTools.FieldRef<Player, Piece> field_Player_m_hoveringPiece = AccessTools.FieldRefAccess<Player, Piece>(nameof(Player.m_hoveringPiece));
            private static MethodInfo method_RepairNearby = AccessTools.Method(typeof(Player_UpdatePlacement_Transpiler), nameof(Player_UpdatePlacement_Transpiler.RepairNearby));

            /// Patches the call to Repair from Player::UpdatePlacement with our own stub which handles repairing multiple pieces rather than just one.
            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                List<CodeInstruction> il = instructions.ToList();

                // Replace call to Player::Repair with our own stub.
                // Our stub calls the original repair multiple times, one for each nearby piece.
                for (int i = 0; i < il.Count; ++i)
                {
                    if (il[i].Calls(method_Player_Repair))
                    {
                        il[i].operand = method_RepairNearby;
                    }
                }

                return il.AsEnumerable();
            }

            public static void RepairNearby(Player instance, ItemDrop.ItemData toolItem, Piece _1)
            {
                Piece selected_piece = instance.GetHoveringPiece();
                Vector3 position = selected_piece != null ? selected_piece.transform.position : instance.transform.position;

                bool m_hovering_missingstation = IsMissingCraftingStation(instance, selected_piece);

                List<Piece> pieces = new List<Piece>();
                Piece.GetAllPiecesInRadius(position, areaRepairRadius.Value, pieces);

                m_repair_count = m_noneed_count = m_missingstation_count = 0;
                Piece original_piece = instance.m_hoveringPiece;

                s_areaRepairDepth++;
                try
                {
                    foreach (Piece piece in pieces)
                    {
                        bool has_stamina = instance.HaveStamina(instance.GetBuildStamina());
                        float eitrCost = toolItem.m_shared.m_attack.m_attackEitr;
                        bool hasEitr = eitrCost <= 0f || instance.HaveEitr(eitrCost);
                        bool uses_durability = toolItem.m_shared.m_useDurability;
                        bool has_durability = toolItem.m_durability > 0.0f;

                        if (!has_stamina || !hasEitr || (uses_durability && !has_durability)) break;

                        s_currentRepairPiece = piece;
                        s_currentRepairPieceMissingStationCounted = false;  // To de-duplicate potential multiple calls to CheckCanRemovePiece (because of mods)

                        // The repair function takes a piece to repair but then completely ignores it and repairs the hovering piece instead... such is Valheim
                        instance.m_hoveringPiece = piece;
                        instance.Repair(toolItem, _1);
                    }
                }
                finally
                {
                    instance.m_hoveringPiece = original_piece; // Reset hovering piece
                    s_currentRepairPiece = null;
                    s_currentRepairPieceMissingStationCounted = false;
                    s_areaRepairDepth--;
                }

                AreaRepairLogger.LogDebug(string.Format("m_hovering_missingstation: {0}", m_hovering_missingstation));
                AreaRepairLogger.LogDebug(string.Format("m_repair_count:            {0}", m_repair_count));
                AreaRepairLogger.LogDebug(string.Format("m_noneed_count:            {0}", m_noneed_count));
                AreaRepairLogger.LogDebug(string.Format("m_missingstation_count:    {0}", m_missingstation_count));

                if (m_hovering_missingstation && m_repair_count == 0)
                {
                    string outstring2 = m_missingstation_count == 1 ? "1 piece is missing the required crafting station" : string.Format("{0} pieces are missing the required crafting station", m_missingstation_count);
                    instance.Message(MessageHud.MessageType.TopLeft, outstring2);
                    instance.Message(MessageHud.MessageType.Center, "$msg_missingstation");
                    return;
                }

                if (m_noneed_count > 0)
                {
                    string outstring3 = m_noneed_count == 1 ? "1 piece does not need repairs" : string.Format("{0} pieces do not need repairs", m_noneed_count);
                    instance.Message(MessageHud.MessageType.TopLeft, outstring3);
                }

                if (m_missingstation_count > 0)
                {
                    string outstring2 = m_missingstation_count == 1 ? "1 piece is missing the required crafting station" : string.Format("{0} pieces are missing the required crafting station", m_missingstation_count);
                    instance.Message(MessageHud.MessageType.TopLeft, outstring2);
                }

                if (m_repair_count > 0)
                {
                    string outstring = m_repair_count == 1 ? "1 piece repaired" : string.Format("{0} pieces repaired", m_repair_count);
                    instance.Message(MessageHud.MessageType.TopLeft, outstring);
                }
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.Repair))]
        public static class Player_Repair_Transpiler
        {
            // typeof(Player).GetMethod("Message", BindingFlags.NonPublic | BindingFlags.Instance);
            private static MethodInfo method_Character_Message = AccessTools.Method(typeof(Character), nameof(Character.Message));
            private static MethodInfo method_MessageRepaired = AccessTools.Method(typeof(Player_Repair_Transpiler), nameof(Player_Repair_Transpiler.MessageRepaired));
            private static MethodInfo method_MessageNoNeed = AccessTools.Method(typeof(Player_Repair_Transpiler), nameof(Player_Repair_Transpiler.MessageNoNeed));

            /// Noops the original message notification when one piece is repaired, and counts them instead - the other transpiler
            /// will dispatch one notification for a batch of repairs using this count.
            [HarmonyTranspiler]
            public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                List<CodeInstruction> il = instructions.ToList();

                // Replace calls to Character::Message with our own noop stub
                // We don't want to spam messages for each piece so we patch the messages out here and dispatch our own messages in the other transpiler.
                // Player.Repair reports success first and an undamaged piece second.
                int count = 0;
                for (int i = 0; i < il.Count; ++i)
                {
                    if (il[i].Calls(method_Character_Message) && count < 2)
                    {
                        il[i].opcode = OpCodes.Call;
                        il[i].operand = count == 0 ? method_MessageRepaired : method_MessageNoNeed;
                        count++;
                    }
                }

                return il.AsEnumerable();
            }

            public static void MessageRepaired(Character _0, MessageHud.MessageType _1, string _2, int _3, Sprite _4, bool log)
            {
                m_repair_count += 1;
            }

            public static void MessageNoNeed(Character _0, MessageHud.MessageType _1, string _2, int _3, Sprite _4, bool log)
            {
                m_noneed_count += 1;
            }
        }

        [HarmonyPatch(typeof(Player), nameof(Player.CheckCanRemovePiece))]
        public static class Player_CheckCanRemovePiece_Patch
        {
            [HarmonyPrefix]
            public static bool Prefix(Player __instance, Piece piece, ref bool __result)
            {
                if (!InAreaRepair)
                    return true; // Run original CheckCanRemovePiece

                bool missing = IsMissingCraftingStation(__instance, piece);

                if (missing)
                {
                    if (piece == s_currentRepairPiece && !s_currentRepairPieceMissingStationCounted)
                    {
                        m_missingstation_count++;
                        s_currentRepairPieceMissingStationCounted = true;
                    }

                    __result = false;
                    return false;  // Skip original CheckCanRemovePiece and return false
                }

                __result = true;
                return false;  // Skip original CheckCanRemovePiece and return true
            }
        }
    }
}

