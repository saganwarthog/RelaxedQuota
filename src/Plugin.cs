using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace RelaxedQuota
{
    // Keeps the Company buying rate fixed, the profit quota at a set value and the deadline from running out,
    // makes routing to a moon free, and shows the day number and the group credits on the two ship monitors instead.
    // Patch targets checked against Lethal Company v81.
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "relaxedquota";
        public const string Name = "RelaxedQuota";
        public const string Version = "0.3.0";
        private const string DayMessage = "relaxedquota.day";

        internal static ManualLogSource Log;
        internal static ConfigEntry<float> BuyingRate;
        internal static ConfigEntry<bool> FreezeDeadline;
        internal static ConfigEntry<int> DeadlineDays;
        internal static ConfigEntry<int> QuotaRequirement;
        internal static ConfigEntry<bool> FreeTravel;
        internal static ConfigEntry<string> DeadlineMonitorText;
        internal static ConfigEntry<string> QuotaMonitorText;
        internal static ConfigEntry<bool> HideDaysLeftPopup;

        private void Awake()
        {
            Log = Logger;
            BuyingRate = Config.Bind("General", "BuyingRate", 1f,
                new ConfigDescription("Company buying rate, kept at this value every day. 1 = 100%.",
                    new AcceptableValueRange<float>(0f, 10f)));
            FreezeDeadline = Config.Bind("General", "FreezeDeadline", true,
                "Keep the deadline from running out: it is reset to DeadlineDays at the end of every day.");
            DeadlineDays = Config.Bind("General", "DeadlineDays", 3,
                new ConfigDescription("Days left that the game keeps internally while FreezeDeadline is on.",
                    new AcceptableValueRange<int>(1, 999)));
            QuotaRequirement = Config.Bind("General", "QuotaRequirement", 0,
                new ConfigDescription("Profit quota to hold. 0 = nothing has to be sold and the quota never rolls over. -1 = leave the game's quota alone.",
                    new AcceptableValueRange<int>(-1, 1000000)));
            FreeTravel = Config.Bind("General", "FreeTravel", true,
                "Routing to a moon costs nothing. The moons list still shows the normal prices. The player at the terminal needs the mod.");
            DeadlineMonitorText = Config.Bind("Monitors", "DeadlineMonitorText", "DAY\\n{day}",
                "Text on the deadline monitor while FreezeDeadline is on. {day} = current day of this save, {credits} = group credits, \\n = new line. Empty = the game's own text.");
            QuotaMonitorText = Config.Bind("Monitors", "QuotaMonitorText", "CREDITS\\n{credits}",
                "Text on the profit quota monitor while QuotaRequirement is 0. Same placeholders. Empty = the game's own text.");
            // Configs written by 0.2.0/0.2.1 hold the old one-line defaults; move them to the new defaults.
            if (DeadlineMonitorText.Value == "DAY {day}") DeadlineMonitorText.Value = (string)DeadlineMonitorText.DefaultValue;
            if (QuotaMonitorText.Value == "CREDITS {credits}") QuotaMonitorText.Value = (string)QuotaMonitorText.DefaultValue;
            HideDaysLeftPopup = Config.Bind("Monitors", "HideDaysLeftPopup", true,
                "Hide the \"X Days Left\" popup at the start of each day while FreezeDeadline is on.");

            var harmony = new Harmony(Guid);
            Patch(harmony, typeof(TimeOfDay), "SetBuyingRateForDay", postfix: nameof(Quiet));
            Patch(harmony, typeof(TimeOfDay), "SyncNewProfitQuotaClientRpc", postfix: nameof(Refresh));
            Patch(harmony, typeof(TimeOfDay), "SetNewProfitQuota", prefix: nameof(SkipRollover));
            // First, so mods that copy the monitor text afterwards (GeneralImprovements) copy ours.
            Patch(harmony, typeof(TimeOfDay), "UpdateProfitQuotaCurrentTime", postfix: nameof(WriteMonitors), postfixPriority: Priority.First);
            Patch(harmony, typeof(StartOfRound), "PassTimeToNextDay", prefix: nameof(BeforeDayPasses), postfix: nameof(Refresh));
            Patch(harmony, typeof(StartOfRound), "SetTimeAndPlanetToSavedSettings", postfix: nameof(Refresh));
            Patch(harmony, typeof(StartOfRound), "OnPlayerConnectedClientRpc", postfix: nameof(Refresh));
            Patch(harmony, typeof(StartOfRound), "SyncCompanyBuyingRateClientRpc", postfix: nameof(Quiet));
            Patch(harmony, typeof(StartOfRound), "ResetShip", postfix: nameof(Refresh));
            Patch(harmony, typeof(HUDManager), "DisplayDaysLeft", prefix: nameof(SkipDaysLeftPopup));
            Patch(harmony, typeof(HUDManager), "Update", postfix: nameof(Poll));
            Patch(harmony, typeof(Terminal), "LoadNewNodeIfAffordable", prefix: nameof(FreeRoute), finalizer: nameof(RestoreRoutePrice));
            Log.LogInfo($"{Name} {Version} loaded: rate {BuyingRate.Value}, freeze {FreezeDeadline.Value} ({DeadlineDays.Value} days), quota {QuotaRequirement.Value}, free travel {FreeTravel.Value}");
        }

        // Each target is patched on its own, so one missing method does not disable the rest.
        private static void Patch(Harmony harmony, Type type, string method, string prefix = null, string postfix = null,
            int postfixPriority = Priority.Normal, string finalizer = null)
        {
            try
            {
                var target = AccessTools.Method(type, method);
                if (target == null) { Log.LogError($"Not found: {type.Name}.{method}"); return; }
                harmony.Patch(target,
                    prefix == null ? null : new HarmonyMethod(typeof(Plugin), prefix),
                    postfix == null ? null : new HarmonyMethod(typeof(Plugin), postfix) { priority = postfixPriority },
                    finalizer: finalizer == null ? null : new HarmonyMethod(typeof(Plugin), finalizer));
            }
            catch (Exception e) { Log.LogError($"Could not patch {type.Name}.{method}: {e.Message}"); }
        }

        // ---- free travel ----

        // The game takes the route cost from the node's itemCost, both for the "route to X?" screen (buyRerouteToMoon -2)
        // and for the confirmation (buyRerouteToMoon = level id), and the host accepts any credit total that is not higher.
        // The price is zeroed only for this call and put back afterwards, so nothing else sees a changed price.
        private static void FreeRoute(TerminalNode node, out int __state)
        {
            __state = -1;
            if (node == null || node.buyRerouteToMoon == -1 || !FreeTravel.Value) return;
            if (StartOfRound.Instance != null && StartOfRound.Instance.isChallengeFile) return;
            __state = node.itemCost;
            node.itemCost = 0;
        }

        private static void RestoreRoutePrice(TerminalNode node, int __state)
        {
            if (node != null && __state >= 0) node.itemCost = __state;
        }

        private static bool Active(out TimeOfDay tod, out StartOfRound sor)
        {
            tod = TimeOfDay.Instance; sor = StartOfRound.Instance;
            return tod != null && sor != null && !sor.isChallengeFile;
        }

        // ---- quota, deadline, buying rate ----

        internal static void Apply(bool refreshMonitors, int extraDays = 0)
        {
            try
            {
                if (!Active(out var tod, out var sor)) return;
                if (FreezeDeadline.Value && tod.totalTime > 0f)
                {
                    tod.timeUntilDeadline = tod.totalTime * (DeadlineDays.Value + extraDays);
                    tod.daysUntilDeadline = DeadlineDays.Value;
                }
                if (QuotaRequirement.Value >= 0) tod.profitQuota = QuotaRequirement.Value;
                sor.companyBuyingRate = BuyingRate.Value;
                if (refreshMonitors) tod.UpdateProfitQuotaCurrentTime();
            }
            catch (Exception e) { Log.LogWarning($"Apply failed: {e.Message}"); }
        }

        private static void Quiet() => Apply(false);
        private static void Refresh() => Apply(true);

        // The game subtracts up to one day here; one spare day keeps its own count at DeadlineDays.
        private static void BeforeDayPasses() => Apply(false, 1);

        // With a quota of 0 the game would see the quota as met after every day and start a new one each time.
        private static bool SkipRollover()
        {
            if (QuotaRequirement.Value != 0 || !Active(out _, out _)) return true;
            Apply(true);
            return false;
        }

        private static bool SkipDaysLeftPopup() =>
            !(HideDaysLeftPopup.Value && FreezeDeadline.Value && Active(out _, out _));

        // ---- monitors ----

        private static Terminal terminal;
        private static float nextTerminalSearch;
        private static int shownDay = int.MinValue, shownCredits = int.MinValue;
        private static bool pollFailed;

        private static bool ShowDeadlineText => FreezeDeadline.Value && DeadlineMonitorText.Value.Trim().Length > 0;
        private static bool ShowQuotaText => QuotaRequirement.Value == 0 && QuotaMonitorText.Value.Trim().Length > 0;

        // Days finished on this save + 1. The game counts finished days on every client but only loads the
        // saved number on the host, so the host sends it to the others (see SyncDay).
        private static int Day(StartOfRound sor) => (sor.gameStats != null ? sor.gameStats.daysSpent : 0) + 1;

        private static int Credits()
        {
            if (terminal == null && Time.realtimeSinceStartup >= nextTerminalSearch)
            {
                nextTerminalSearch = Time.realtimeSinceStartup + 1f;
                terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
            }
            return terminal != null ? terminal.groupCredits : 0;
        }

        private static string Fill(string template, int day, int credits) =>
            template.Replace("\\n", "\n").Replace("{days}", day.ToString()).Replace("{day}", day.ToString())
                .Replace("{credits}", credits.ToString());

        // Runs after the game has written its own deadline / quota text.
        private static void WriteMonitors()
        {
            try
            {
                if (!Active(out _, out var sor)) return;
                int day = Day(sor), credits = Credits();
                if (ShowDeadlineText && sor.deadlineMonitorText != null)
                    sor.deadlineMonitorText.text = Fill(DeadlineMonitorText.Value, day, credits);
                if (ShowQuotaText && sor.profitQuotaMonitorText != null)
                    sor.profitQuotaMonitorText.text = Fill(QuotaMonitorText.Value, day, credits);
                shownDay = day; shownCredits = credits;
            }
            catch (Exception e) { Log.LogWarning($"Monitor text failed: {e.Message}"); }
        }

        // Every frame, cheap: when the day or the credits changed, has the game redraw its monitor text. That runs
        // WriteMonitors and then any other mod's copy of the text (GeneralImprovements draws its own screens).
        private static void Poll()
        {
            try
            {
                if (!Active(out var tod, out var sor)) return;
                SyncDay(sor);
                if (!ShowDeadlineText && !ShowQuotaText) return;
                int day = Day(sor), credits = Credits();
                if (day == shownDay && credits == shownCredits) return;
                shownDay = day; shownCredits = credits;
                tod.UpdateProfitQuotaCurrentTime();
            }
            catch (Exception e)
            {
                if (!pollFailed) { pollFailed = true; Log.LogWarning($"Poll failed: {e}"); }
            }
        }

        // ---- day number for players who joined a loaded save ----

        private static CustomMessagingManager registeredOn;
        private static int sentDays = int.MinValue;
        private static float nextSend;

        private static void SyncDay(StartOfRound sor)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening || nm.CustomMessagingManager == null || sor.gameStats == null) return;
            var cmm = nm.CustomMessagingManager;
            if (!ReferenceEquals(cmm, registeredOn))
            {
                cmm.RegisterNamedMessageHandler(DayMessage, OnDayMessage);
                registeredOn = cmm; sentDays = int.MinValue; nextSend = 0f;
            }
            if (!nm.IsServer) return;
            int days = sor.gameStats.daysSpent;
            if (days == sentDays && Time.realtimeSinceStartup < nextSend) return;
            sentDays = days; nextSend = Time.realtimeSinceStartup + 10f;
            if (nm.ConnectedClientsIds.Count <= 1) return;
            using (var writer = new FastBufferWriter(sizeof(int), Allocator.Temp))
            {
                writer.WriteValueSafe(days);
                cmm.SendNamedMessageToAll(DayMessage, writer, NetworkDelivery.ReliableSequenced);
            }
        }

        private static void OnDayMessage(ulong sender, FastBufferReader reader)
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || nm.IsServer || sender != NetworkManager.ServerClientId) return;
                reader.ReadValueSafe(out int days);
                var sor = StartOfRound.Instance;
                if (sor != null && sor.gameStats != null && days >= 0) sor.gameStats.daysSpent = days;
            }
            catch (Exception e) { Log.LogWarning($"Day message failed: {e.Message}"); }
        }
    }
}
