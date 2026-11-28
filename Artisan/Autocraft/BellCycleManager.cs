using Artisan.GameInterop;
using Artisan.IPC;
using Artisan.RawInformation;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.Logging;
using ECommons.Reflection;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static ECommons.GenericHelpers;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Artisan.Autocraft
{
    internal static unsafe class BellCycleManager
    {
        internal enum BellState
        {
            Idle,
            MovingToBell,
            OpeningBell,
            WaitingForAutoRetainer,
            RunningRestocky,
            ClosingBell,
            ReturningToOrigin,
        }

        private static readonly Dictionary<uint, List<(uint BaseId, Vector3 Position)>> ZoneBellCache = new();
        private static HashSet<uint>? _bellEObjIds;

        private static BellState _state = BellState.Idle;
        private static Vector3 _targetBellPos;
        private static Vector3 _originPosition;
        private static uint _originTerritory;
        private static bool _hasOrigin;
        private static bool _restockyRanThisVisit;
        private static bool _restockyTriggeredExplicitly;
        private static bool _forceRunImmediate;

        private static DateTime _nextScheduledCycle = DateTime.MinValue;
        private static DateTime _lastCompletedCycle = DateTime.MinValue;
        private static DateTime _stateStartTime;
        private static DateTime _idleDebounceStart;
        private static DateTime _lastProgressTime;
        private static float _lastRecordedDistance;
        private static DateTime _nextActionThrottle;

        internal static bool AfkModeActive { get; set; } = false;
        internal static bool IsBusy => _state != BellState.Idle;
        internal static string StatusText { get; private set; } = string.Empty;

        internal static bool IsAutoRetainerLoaded =>
            Svc.PluginInterface.InstalledPlugins.Any(x => x.InternalName == "AutoRetainer" && x.IsLoaded);

        internal static bool IsRestockyLoaded =>
            Svc.PluginInterface.InstalledPlugins.Any(x => x.InternalName is "Restocky" or "Restocker" && x.IsLoaded);

        internal static void ResetScheduleOnStart()
        {
            if (_nextScheduledCycle == DateTime.MinValue || _nextScheduledCycle < DateTime.Now)
            {
                _nextScheduledCycle = DateTime.Now.AddMinutes(Math.Max(5, P.Config.BellCycleIntervalMinutes));
            }
        }

        internal static void TriggerNow()
        {
            _forceRunImmediate = true;
            if (!CraftingListUI_IsActive() && !Endurance.Enable)
            {
                AfkModeActive = true;
            }
            DuoLog.Information("[Bell Cycle] Manual Summoning Bell cycle queued (AutoRetainer + Restocky).");
        }

        private static bool CraftingListUI_IsActive() =>
            CraftingLists.CraftingListUI.Processing && !CraftingLists.CraftingListFunctions.Paused;

        internal static void AbortBellCycle()
        {
            if (_state != BellState.Idle)
            {
                NavmeshIPC.Stop();
                _state = BellState.Idle;
                _hasOrigin = false;
                _forceRunImmediate = false;
                StatusText = string.Empty;
            }
        }

        internal static TimeSpan GetTimeUntilNextCycle()
        {
            if (_forceRunImmediate)
                return TimeSpan.Zero;

            if (_nextScheduledCycle == DateTime.MinValue)
                return TimeSpan.FromMinutes(Math.Max(5, P.Config.BellCycleIntervalMinutes));

            var diff = _nextScheduledCycle - DateTime.Now;
            return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
        }

        internal static bool IsAutoRetainerBusy()
        {
            if (!IsAutoRetainerLoaded) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy").InvokeFunc();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return false;
            }
        }

        internal static void UnsuppressAutoRetainer()
        {
            if (!IsAutoRetainerLoaded) return;
            try
            {
                bool suppressed = Svc.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.GetSuppressed").InvokeFunc();
                if (suppressed)
                {
                    Svc.PluginInterface.GetIpcSubscriber<bool, object>("AutoRetainer.SetSuppressed").InvokeAction(false);
                }
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }
        }

        private static bool TryGetRestockyPlugin(out object? plugin)
        {
            plugin = null;
            if (!IsRestockyLoaded) return false;

            if (DalamudReflector.TryGetDalamudPlugin("Restocky", out var p1, false, true) && p1 != null)
            {
                plugin = p1;
                return true;
            }
            if (DalamudReflector.TryGetDalamudPlugin("Restocker", out var p2, false, true) && p2 != null)
            {
                plugin = p2;
                return true;
            }
            return false;
        }

        internal static bool IsRestockyBusy(out string detail)
        {
            detail = string.Empty;
            if (!TryGetRestockyPlugin(out var pl) || pl == null)
                return false;

            try
            {
                var autoCycle = pl.GetFoP("AutoCycle");
                var executor = pl.GetFoP("Executor");
                bool cycleRunning = autoCycle != null && autoCycle.GetFoP<bool>("CycleRunning");
                bool execRunning = executor != null && executor.GetFoP<bool>("IsRunning");

                if (cycleRunning || execRunning)
                {
                    var label = executor?.GetFoP<string>("CurrentStateLabel");
                    if (!string.IsNullOrWhiteSpace(label))
                        detail = label;
                    return true;
                }
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }

            return false;
        }

        private static bool TryStartRestockyFullCycle()
        {
            if (!TryGetRestockyPlugin(out var pl) || pl == null)
                return false;

            try
            {
                var autoCycle = pl.GetFoP("AutoCycle");
                if (autoCycle == null) return false;

                var started = autoCycle.Call<bool>("RunOnce", []);
                Svc.Log.Information($"[Bell Cycle] Invoked Restocky AutoCycle.RunOnce() -> {started}");
                return started;
            }
            catch (Exception ex)
            {
                Svc.Log.Warning(ex, "[Bell Cycle] Failed to invoke Restocky RunOnce()");
                return false;
            }
        }

        private static void CloseRestockyMainWindowIfOpen()
        {
            if (!P.Config.CloseRestockyWindowAfterBell) return;
            if (!TryGetRestockyPlugin(out var pl) || pl == null) return;

            try
            {
                var mainWin = pl.GetFoP("MainWindow");
                mainWin?.SetFoP("IsOpen", false);
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }
        }

        /// <summary>
        /// Checks AutoRetainer's OfflineCharacterData to see:
        /// 1. Whether all active retainers with ventures have completed (or if another finishes within 120s so we wait for both),
        /// 2. Whether a venture is finishing within the next 180s when the hourly timer expires.
        /// </summary>
        private static void EvaluateVentureTimings(out bool anyCompletedNow, out bool anotherFinishingVerySoon, out long minPositiveSecondsRemaining)
        {
            anyCompletedNow = false;
            anotherFinishingVerySoon = false;
            minPositiveSecondsRemaining = long.MaxValue;

            if (!IsAutoRetainerLoaded || P.AutoRetainerAPI == null || !Svc.ClientState.IsLoggedIn)
                return;

            try
            {
                ulong cid = Svc.PlayerState.ContentId;
                if (cid == 0) return;

                var ocd = P.AutoRetainerAPI.GetOfflineCharacterData(cid);
                if (ocd == null || ocd.Ventures < 2 || ocd.RetainerData == null || ocd.RetainerData.Count == 0)
                    return;

                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (var ret in ocd.RetainerData)
                {
                    if (!ret.HasVenture || ret.VentureEndsAt <= 0)
                        continue;

                    long rem = ret.VentureEndsAt - nowUnix;
                    if (rem <= -3) // 3s buffer past completion so server recognizes venture complete
                    {
                        anyCompletedNow = true;
                    }
                    else if (rem > -3)
                    {
                        long waitSec = Math.Max(1, rem + 3);
                        if (waitSec < minPositiveSecondsRemaining)
                            minPositiveSecondsRemaining = waitSec;

                        if (waitSec <= 120)
                            anotherFinishingVerySoon = true;
                    }
                }
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }
        }

        private static bool IsBellName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.EqualsIgnoreCaseAny(RetainerInfo.BellName, "Summoning Bell", "リテイナーベル");
        }

        private static HashSet<uint> GetBellEObjIds()
        {
            if (_bellEObjIds != null)
                return _bellEObjIds;

            _bellEObjIds = new HashSet<uint> { 2000401, 2000403, 196630 };
            try
            {
                var sheet = Svc.Data.GetExcelSheet<EObjName>();
                if (sheet != null)
                {
                    var targetSingular = RetainerInfo.BellName;
                    foreach (var row in sheet)
                    {
                        var s = row.Singular.ToString();
                        if (!string.IsNullOrEmpty(s) && s.EqualsIgnoreCaseAny(targetSingular, "Summoning Bell", "リテイナーベル"))
                        {
                            _bellEObjIds.Add(row.RowId);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }

            return _bellEObjIds;
        }

        private static List<(uint BaseId, Vector3 Position)> GetStaticZoneBells(uint territoryId)
        {
            if (ZoneBellCache.TryGetValue(territoryId, out var cached))
                return cached;

            var list = new List<(uint BaseId, Vector3 Position)>();
            try
            {
                var bellIds = GetBellEObjIds();
                var territorySheet = Svc.Data.GetExcelSheet<TerritoryType>();
                if (territorySheet != null && territorySheet.TryGetRow(territoryId, out var territory))
                {
                    var bg = territory.Bg.ToString();
                    var levelIdx = bg.IndexOf("/level/", StringComparison.OrdinalIgnoreCase);
                    if (levelIdx > 0)
                    {
                        var lgbPath = "bg/" + bg.Substring(0, levelIdx + 1) + "level/planevent.lgb";
                        var lgb = Svc.Data.GetFile<LgbFile>(lgbPath);
                        if (lgb != null)
                        {
                            foreach (var layer in lgb.Layers)
                            {
                                foreach (var inst in layer.InstanceObjects)
                                {
                                    if (inst.AssetType == LayerEntryType.EventObject &&
                                        inst.Object is LayerCommon.EventInstanceObject eobj)
                                    {
                                        var baseId = eobj.ParentData.BaseId;
                                        if (baseId != 0 && bellIds.Contains(baseId))
                                        {
                                            var t = inst.Transform.Translation;
                                            list.Add((baseId, new Vector3(t.X, t.Y, t.Z)));
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }

            ZoneBellCache[territoryId] = list;
            return list;
        }

        internal static bool TryFindNearestBell(out IGameObject? liveBell, out Vector3 bellPos, out float distance)
        {
            liveBell = null;
            bellPos = default;
            distance = float.MaxValue;

            if (Svc.Objects.LocalPlayer == null) return false;
            var playerPos = Svc.Objects.LocalPlayer.Position;

            // 1. Check reachable bell right next to player first
            var immediateBell = RetainerInfo.GetReachableRetainerBell();
            if (immediateBell != null)
            {
                liveBell = immediateBell;
                bellPos = immediateBell.Position;
                distance = Vector3.Distance(playerPos, bellPos);
                return true;
            }

            // 2. Check all loaded bells in Svc.Objects (catches indoor Housing / Apartment / Inn / City bells)
            foreach (var obj in Svc.Objects)
            {
                if (obj.ObjectKind is not ObjectKind.EventObj and not ObjectKind.HousingEventObject)
                    continue;
                if (!obj.IsTargetable)
                    continue;
                if (!IsBellName(obj.Name.ToString()))
                    continue;

                float d = Vector3.Distance(playerPos, obj.Position);
                if (d < distance)
                {
                    liveBell = obj;
                    bellPos = obj.Position;
                    distance = d;
                }
            }

            if (liveBell != null)
                return true;

            // 3. Check static zone LGB bells (> 100y away in cities / wards)
            var staticBells = GetStaticZoneBells(Svc.ClientState.TerritoryType);
            foreach (var sb in staticBells)
            {
                float d = Vector3.Distance(playerPos, sb.Position);
                if (d < distance)
                {
                    bellPos = sb.Position;
                    distance = d;
                }
            }

            return distance < float.MaxValue;
        }

        internal static bool CanReachAnyBell()
        {
            if (RetainerInfo.GetReachableRetainerBell() != null)
                return true;

            if (P.Config.AutoMoveToBell && NavmeshIPC.IsEnabled && TryFindNearestBell(out _, out _, out _))
                return true;

            return false;
        }

        internal static bool ShouldTriggerBellCycle()
        {
            if (IsBusy)
                return true;

            if (!P.Config.EnableHourlyBellCycle && !_forceRunImmediate)
                return false;

            if (!IsAutoRetainerLoaded && !IsRestockyLoaded)
                return false;

            if (!CanReachAnyBell())
                return false;

            if (_forceRunImmediate)
                return true;

            ResetScheduleOnStart();

            EvaluateVentureTimings(out bool anyVentureComplete, out bool anotherFinishingSoon, out long minPosRem);

            // Smart Venture Sync: if retainers finished Quick Exploration (and at least 15m passed since last bell visit)
            if (P.Config.SyncBellWithVentures && anyVentureComplete && (DateTime.Now - _lastCompletedCycle).TotalMinutes >= 15)
            {
                // If a 2nd retainer finishes within 120s (e.g. 30s behind the 1st), keep crafting for those few seconds so both get sent together!
                if (anotherFinishingSoon)
                    return false;

                return true;
            }

            // Hourly scheduled timer:
            if (DateTime.Now >= _nextScheduledCycle)
            {
                // If a retainer's Quick Exploration is finishing within <= 180s, wait those extra seconds so we don't miss it!
                if (P.Config.SyncBellWithVentures && minPosRem <= 180)
                    return false;

                return true;
            }

            return false;
        }

        private static bool IsRetainerListReady(out AtkUnitBase* addon)
        {
            addon = null;
            if (TryGetAddonByName<AtkUnitBase>("RetainerList", out var rl) && rl != null && IsAddonReady(rl))
            {
                addon = rl;
                return true;
            }
            return false;
        }

        private static void FinishAndScheduleNext(string logMessage)
        {
            _state = BellState.Idle;
            _hasOrigin = false;
            _forceRunImmediate = false;
            _lastCompletedCycle = DateTime.Now;
            _nextScheduledCycle = DateTime.Now.AddMinutes(Math.Max(5, P.Config.BellCycleIntervalMinutes));
            StatusText = string.Empty;
            CloseRestockyMainWindowIfOpen();
            DuoLog.Information($"{logMessage} Next Bell cycle in {P.Config.BellCycleIntervalMinutes} min.");
        }

        /// <summary>
        /// Returns false while the Bell cycle is actively running (so Artisan waits cleanly between crafts);
        /// returns true when idle or finished.
        /// </summary>
        internal static bool ProcessBellCycle()
        {
            if (Svc.Objects.LocalPlayer == null)
                return true;

            if (_state == BellState.Idle)
            {
                if (!ShouldTriggerBellCycle())
                    return true;

                // Must stand up out of Crafting Stance before clicking or walking to a Summoning Bell
                if (Crafting.CurState != Crafting.State.IdleNormal ||
                    Svc.Condition[ConditionFlag.Crafting] ||
                    Svc.Condition[ConditionFlag.PreparingToCraft])
                {
                    return false;
                }

                if (!TryFindNearestBell(out var liveBell, out var bellPos, out var bellDist))
                {
                    _forceRunImmediate = false;
                    _nextScheduledCycle = DateTime.Now.AddMinutes(5);
                    DuoLog.Warning("[Bell Cycle] No Summoning Bell found in current zone; retrying later.");
                    return true;
                }

                UnsuppressAutoRetainer();
                _restockyRanThisVisit = false;
                _restockyTriggeredExplicitly = false;
                _forceRunImmediate = false;

                float validRange = liveBell != null ? RetainerInfo.GetValidInteractionDistance(liveBell) : 4.4f;
                if (liveBell != null && bellDist < validRange)
                {
                    _hasOrigin = false;
                    _targetBellPos = liveBell.Position;
                    _state = BellState.OpeningBell;
                    _stateStartTime = DateTime.Now;
                    _nextActionThrottle = DateTime.Now;
                    StatusText = "Opening nearby Summoning Bell...";
                    DuoLog.Information("[Bell Cycle] Opening nearby Summoning Bell for AutoRetainer & Restocky...");
                    return false;
                }

                if (P.Config.AutoMoveToBell && NavmeshIPC.IsEnabled)
                {
                    _originPosition = Svc.Objects.LocalPlayer.Position;
                    _originTerritory = Svc.ClientState.TerritoryType;
                    _hasOrigin = P.Config.ReturnAfterBellCycle;
                    _targetBellPos = bellPos;
                    _state = BellState.MovingToBell;
                    _stateStartTime = DateTime.Now;
                    _lastProgressTime = DateTime.Now;
                    _lastRecordedDistance = bellDist;
                    _nextActionThrottle = DateTime.Now;
                    StatusText = $"Walking to Summoning Bell ({bellDist:F1}y)...";
                    DuoLog.Information($"[Bell Cycle] Walking to nearest Summoning Bell ({bellDist:F1}y away)...");
                    return false;
                }

                return true;
            }

            var playerPos = Svc.Objects.LocalPlayer.Position;

            switch (_state)
            {
                case BellState.MovingToBell:
                {
                    var reachable = RetainerInfo.GetReachableRetainerBell();
                    if (reachable != null)
                    {
                        NavmeshIPC.Stop();
                        _targetBellPos = reachable.Position;
                        _state = BellState.OpeningBell;
                        _stateStartTime = DateTime.Now;
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(300);
                        StatusText = "Opening Summoning Bell...";
                        return false;
                    }

                    if (TryFindNearestBell(out var liveBell, out var latestPos, out _) && liveBell != null)
                        _targetBellPos = latestPos;

                    float dist = Vector3.Distance(playerPos, _targetBellPos);
                    StatusText = $"Walking to Summoning Bell ({dist:F1}y)...";

                    if (!NavmeshIPC.IsReady())
                    {
                        float prog = NavmeshIPC.GetBuildProgress();
                        StatusText = prog >= 0 ? $"Building navmesh ({prog * 100f:F0}%)..." : "Waiting for vnavmesh...";
                        if ((DateTime.Now - _stateStartTime).TotalSeconds > 60)
                        {
                            AbortBellCycle();
                            _nextScheduledCycle = DateTime.Now.AddMinutes(5);
                        }
                        return false;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 120)
                    {
                        NavmeshIPC.Stop();
                        DuoLog.Warning("[Bell Cycle] Timed out walking to Summoning Bell.");
                        if (_hasOrigin && Vector3.Distance(playerPos, _originPosition) > 2.5f)
                        {
                            _state = BellState.ReturningToOrigin;
                            _stateStartTime = DateTime.Now;
                            _lastProgressTime = DateTime.Now;
                            _lastRecordedDistance = Vector3.Distance(playerPos, _originPosition);
                            return false;
                        }
                        AbortBellCycle();
                        _nextScheduledCycle = DateTime.Now.AddMinutes(10);
                        return true;
                    }

                    if (DateTime.Now >= _nextActionThrottle && !NavmeshIPC.IsRunning() && !NavmeshIPC.PathfindInProgress())
                    {
                        if (!NavmeshIPC.MoveCloseTo(_targetBellPos, false, 3.0f))
                            NavmeshIPC.MoveTo(_targetBellPos, false);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(1200);
                    }

                    return false;
                }

                case BellState.OpeningBell:
                {
                    StatusText = "Opening Summoning Bell...";

                    if (Svc.Condition[ConditionFlag.OccupiedSummoningBell] && IsRetainerListReady(out _))
                    {
                        _state = BellState.WaitingForAutoRetainer;
                        _stateStartTime = DateTime.Now;
                        _idleDebounceStart = DateTime.MinValue;
                        StatusText = "Waiting for AutoRetainer ventures...";
                        return false;
                    }

                    if (DateTime.Now < _nextActionThrottle)
                        return false;

                    if (Svc.Condition[ConditionFlag.Mounted])
                    {
                        ActionManager.Instance()->UseAction(ActionType.GeneralAction, 23);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(500);
                        return false;
                    }

                    if (TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
                    {
                        new AddonMaster.Talk((IntPtr)talk).Click();
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
                        return false;
                    }

                    var bell = RetainerInfo.GetReachableRetainerBell();
                    if (bell != null)
                    {
                        Svc.Targets.Target = bell;
                        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)bell.Address, false);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(1000);
                    }
                    else if (P.Config.AutoMoveToBell && NavmeshIPC.IsEnabled && TryFindNearestBell(out _, out var bp, out var bd))
                    {
                        _targetBellPos = bp;
                        _state = BellState.MovingToBell;
                        _stateStartTime = DateTime.Now;
                        _lastProgressTime = DateTime.Now;
                        _lastRecordedDistance = bd;
                        return false;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 20)
                    {
                        DuoLog.Warning("[Bell Cycle] Could not open Summoning Bell.");
                        _state = BellState.ClosingBell;
                        _stateStartTime = DateTime.Now;
                    }

                    return false;
                }

                case BellState.WaitingForAutoRetainer:
                {
                    bool arBusy = IsAutoRetainerBusy();
                    bool restockyBusy = IsRestockyBusy(out var restockyDetail);
                    if (restockyBusy)
                        _restockyRanThisVisit = true;

                    if (arBusy)
                    {
                        _idleDebounceStart = DateTime.MinValue;
                        StatusText = "AutoRetainer sending retainers on Quick Exploration...";
                        return false;
                    }

                    if (restockyBusy)
                    {
                        _idleDebounceStart = DateTime.MinValue;
                        StatusText = string.IsNullOrEmpty(restockyDetail)
                            ? "Restocky repricing & restocking items..."
                            : $"Restocky: {restockyDetail}";
                        return false;
                    }

                    // Give AutoRetainer at least 3.2s after RetainerList opens to start processing ventures
                    if ((DateTime.Now - _stateStartTime).TotalSeconds < 3.2)
                    {
                        StatusText = "Checking AutoRetainer ventures...";
                        return false;
                    }

                    if (_idleDebounceStart == DateTime.MinValue)
                        _idleDebounceStart = DateTime.Now;

                    if ((DateTime.Now - _idleDebounceStart).TotalSeconds < 2.5)
                        return false;

                    // AutoRetainer is now idle! Trigger Restocky full cycle if loaded & hasn't run yet
                    if (IsRestockyLoaded && !_restockyRanThisVisit && !_restockyTriggeredExplicitly)
                    {
                        _state = BellState.RunningRestocky;
                        _stateStartTime = DateTime.Now;
                        _idleDebounceStart = DateTime.MinValue;
                        _nextActionThrottle = DateTime.Now;
                        StatusText = "Starting Restocky price & stock refresh...";
                        return false;
                    }

                    _state = BellState.ClosingBell;
                    _stateStartTime = DateTime.Now;
                    _nextActionThrottle = DateTime.Now;
                    return false;
                }

                case BellState.RunningRestocky:
                {
                    bool arBusy = IsAutoRetainerBusy();
                    bool restockyBusy = IsRestockyBusy(out var restockyDetail);

                    if (!_restockyTriggeredExplicitly)
                    {
                        if (DateTime.Now < _nextActionThrottle)
                            return false;

                        if (!IsRetainerListReady(out _))
                        {
                            // Wait briefly for RetainerList to be visible/ready
                            if ((DateTime.Now - _stateStartTime).TotalSeconds > 10)
                            {
                                _state = BellState.ClosingBell;
                                _stateStartTime = DateTime.Now;
                            }
                            return false;
                        }

                        _restockyTriggeredExplicitly = true;
                        bool started = TryStartRestockyFullCycle();
                        if (started)
                        {
                            _restockyRanThisVisit = true;
                            _stateStartTime = DateTime.Now;
                            _idleDebounceStart = DateTime.MinValue;
                            StatusText = "Restocky repricing & restocking items...";
                            return false;
                        }
                        else
                        {
                            // No retainers or could not start; proceed to close bell
                            _state = BellState.ClosingBell;
                            _stateStartTime = DateTime.Now;
                            return false;
                        }
                    }

                    if (restockyBusy || arBusy)
                    {
                        _idleDebounceStart = DateTime.MinValue;
                        StatusText = !string.IsNullOrEmpty(restockyDetail)
                            ? $"Restocky: {restockyDetail}"
                            : "Restocky repricing & restocking items...";

                        // Generous 12-minute cap for large multi-retainer restock runs
                        if ((DateTime.Now - _stateStartTime).TotalMinutes > 12)
                        {
                            DuoLog.Warning("[Bell Cycle] Restocky cycle exceeded 12m timeout; closing bell.");
                            _state = BellState.ClosingBell;
                            _stateStartTime = DateTime.Now;
                        }
                        return false;
                    }

                    if (_idleDebounceStart == DateTime.MinValue)
                        _idleDebounceStart = DateTime.Now;

                    if ((DateTime.Now - _idleDebounceStart).TotalSeconds < 2.5)
                        return false;

                    _state = BellState.ClosingBell;
                    _stateStartTime = DateTime.Now;
                    _nextActionThrottle = DateTime.Now;
                    return false;
                }

                case BellState.ClosingBell:
                {
                    StatusText = "Closing Summoning Bell...";
                    UnsuppressAutoRetainer();

                    if (!Svc.Condition[ConditionFlag.OccupiedSummoningBell] && !IsRetainerListReady(out _))
                    {
                        if (_hasOrigin &&
                            P.Config.ReturnAfterBellCycle &&
                            NavmeshIPC.IsEnabled &&
                            Svc.ClientState.TerritoryType == _originTerritory &&
                            Vector3.Distance(playerPos, _originPosition) > 2.5f)
                        {
                            float retDist = Vector3.Distance(playerPos, _originPosition);
                            _state = BellState.ReturningToOrigin;
                            _stateStartTime = DateTime.Now;
                            _lastProgressTime = DateTime.Now;
                            _lastRecordedDistance = retDist;
                            _nextActionThrottle = DateTime.Now;
                            StatusText = $"Returning to crafting spot ({retDist:F1}y)...";
                            return false;
                        }

                        FinishAndScheduleNext("[Bell Cycle] AutoRetainer & Restocky completed!");
                        return true;
                    }

                    if (DateTime.Now < _nextActionThrottle)
                        return false;

                    if (TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
                    {
                        new AddonMaster.Talk((IntPtr)talk).Click();
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
                        return false;
                    }

                    if (TryGetAddonByName<AtkUnitBase>("RetainerSell", out var rs) && rs->IsVisible)
                    {
                        Callback.Fire(rs, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(350);
                        return false;
                    }

                    if (TryGetAddonByName<AtkUnitBase>("RetainerSellList", out var rsl) && rsl->IsVisible)
                    {
                        Callback.Fire(rsl, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(350);
                        return false;
                    }

                    if (TryGetAddonByName<AddonSelectString>("SelectString", out var selStr) && selStr->AtkUnitBase.IsVisible)
                    {
                        Callback.Fire(&selStr->AtkUnitBase, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(400);
                        return false;
                    }

                    if (TryGetAddonByName<AtkUnitBase>("RetainerList", out var rl) && rl->IsVisible)
                    {
                        Callback.Fire(rl, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(500);
                        return false;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 15)
                    {
                        FinishAndScheduleNext("[Bell Cycle] Finished bell cycle.");
                        return true;
                    }

                    return false;
                }

                case BellState.ReturningToOrigin:
                {
                    float dist = Vector3.Distance(playerPos, _originPosition);
                    StatusText = $"Returning to crafting spot ({dist:F1}y)...";

                    if (dist <= 2.4f)
                    {
                        NavmeshIPC.Stop();
                        if (Svc.Condition[ConditionFlag.Mounted])
                        {
                            if (DateTime.Now >= _nextActionThrottle)
                            {
                                ActionManager.Instance()->UseAction(ActionType.GeneralAction, 23);
                                _nextActionThrottle = DateTime.Now.AddMilliseconds(500);
                            }
                            return false;
                        }

                        FinishAndScheduleNext("[Bell Cycle] AutoRetainer & Restocky completed! Returned to crafting spot.");
                        return true;
                    }

                    if ((DateTime.Now - _lastProgressTime).TotalSeconds >= 6.0)
                    {
                        if (!NavmeshIPC.PathfindInProgress() && !NavmeshIPC.IsRunning() && dist <= 5.5f)
                        {
                            NavmeshIPC.Stop();
                            FinishAndScheduleNext("[Bell Cycle] AutoRetainer & Restocky completed!");
                            return true;
                        }

                        if (!NavmeshIPC.PathfindInProgress() && (_lastRecordedDistance - dist) < 1.0f && (DateTime.Now - _stateStartTime).TotalSeconds > 12)
                        {
                            NavmeshIPC.Stop();
                            FinishAndScheduleNext("[Bell Cycle] AutoRetainer & Restocky completed!");
                            return true;
                        }

                        _lastRecordedDistance = dist;
                        _lastProgressTime = DateTime.Now;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 90)
                    {
                        NavmeshIPC.Stop();
                        FinishAndScheduleNext("[Bell Cycle] AutoRetainer & Restocky completed!");
                        return true;
                    }

                    if (DateTime.Now >= _nextActionThrottle && !NavmeshIPC.IsRunning() && !NavmeshIPC.PathfindInProgress())
                    {
                        NavmeshIPC.MoveTo(_originPosition, false);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(1200);
                    }

                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Runs on framework tick when AfkModeActive is true after a Crafting List finishes (or when manually enabled via /artisan bell).
        /// </summary>
        internal static void UpdateAfkMode()
        {
            if (!AfkModeActive)
                return;

            if (CraftingLists.CraftingListUI.Processing || Endurance.Enable)
                return;

            if (!Svc.ClientState.IsLoggedIn ||
                Svc.Condition[ConditionFlag.BoundByDuty] ||
                Svc.Condition[ConditionFlag.InCombat] ||
                Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent])
            {
                return;
            }

            if (PreCrafting.Tasks.Count > 0)
                return;

            if (!ProcessBellCycle())
            {
                if (Crafting.CurState != Crafting.State.IdleNormal)
                    PreCrafting.Tasks.Add((() => PreCrafting.TaskExitCraft(), TimeSpan.FromMilliseconds(200)));
            }
        }
    }
}
