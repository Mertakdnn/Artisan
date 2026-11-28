using Artisan.CraftingLists;
using Artisan.GameInterop;
using Artisan.IPC;
using Artisan.RawInformation;
using Artisan.RawInformation.Character;
using Artisan.Tasks;
using Artisan.UI;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.ExcelServices;
using ECommons.Logging;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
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
    internal unsafe class RepairManager
    {
        private const uint RepairShopHandlerId = 720915;

        internal enum MenderNavState
        {
            Idle,
            MovingToMender,
            InteractingWithMender,
            RepairingAtMender,
            ClosingRepairWindow,
            ReturningToOrigin,
        }

        private static readonly InventoryType[] AllGearContainers =
        [
            InventoryType.EquippedItems,
            InventoryType.ArmoryMainHand,
            (InventoryType)3200, // ArmoryOffHand
            (InventoryType)3201, // ArmoryHead
            (InventoryType)3202, // ArmoryBody
            (InventoryType)3203, // ArmoryHands
            (InventoryType)3204, // ArmoryWaist
            (InventoryType)3205, // ArmoryLegs
            (InventoryType)3206, // ArmoryFeets
            (InventoryType)3207, // ArmoryEar
            (InventoryType)3208, // ArmoryNeck
            (InventoryType)3209, // ArmoryWrist
            (InventoryType)3300, // ArmoryRings
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4,
        ];

        private static readonly string[] RepairMenuKeywords =
        [
            "Repair",
            "Request Repairs",
            "Mender",
            "修理",
            "Reparatur",
            "Répar",
        ];

        private static readonly Dictionary<uint, List<(uint BaseId, Vector3 Position)>> ZoneMenderCache = new();
        private static readonly Dictionary<(uint BaseId, int ApproxX, int ApproxZ), DateTime> UnreachableMenders = new();

        private static MenderNavState _menderState = MenderNavState.Idle;
        private static uint _targetNpcBaseId;
        private static Vector3 _targetPosition;
        private static Vector3 _originPosition;
        private static uint _originTerritory;
        private static bool _hasOrigin;
        private static bool _repairClickedAtLeastOnce;
        private static DateTime _stateStartTime;
        private static DateTime _lastProgressTime;
        private static float _lastRecordedDistance;
        private static DateTime _nextActionThrottle;
        private static DateTime _nextRetry;

        internal static bool IsBusyWithMender => _menderState != MenderNavState.Idle;
        internal static string StatusText { get; private set; } = string.Empty;

        internal static void AbortMenderNavigation()
        {
            if (_menderState != MenderNavState.Idle)
            {
                NavmeshIPC.Stop();
                YesAlready.Unlock();
                _menderState = MenderNavState.Idle;
                _hasOrigin = false;
                _repairClickedAtLeastOnce = false;
                StatusText = string.Empty;
            }
        }

        internal static void Repair()
        {
            if (TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var yesNo) && yesNo->IsVisible)
                return;

            if (TryGetAddonByName<AddonRepair>("Repair", out var addon) && addon->AtkUnitBase.IsVisible && addon->RepairAllButton != null && addon->RepairAllButton->IsEnabled && Throttler.Throttle(500))
            {
                new AddonMaster.Repair((IntPtr)addon).RepairAll();
            }
        }

        internal static void ConfirmYesNo()
        {
            if (TryGetAddonByName<AddonRepair>("Repair", out var r) &&
                r->AtkUnitBase.IsVisible && TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var addon) &&
                addon->AtkUnitBase.IsVisible &&
                addon->YesButton is not null &&
                addon->YesButton->IsEnabled &&
                addon->AtkUnitBase.GetNodeById(2)->IsVisible())
            {
                new AddonMaster.SelectYesno((IntPtr)addon).Yes();
            }
        }

        internal static bool HasDarkMatterOrBetter(uint darkMatterID)
        {
            var repairResources = Svc.Data.Excel.GetSheet<ItemRepairResource>();
            foreach (var dm in repairResources)
            {
                if (dm.Item.RowId < darkMatterID)
                    continue;

                if (InventoryManager.Instance()->GetInventoryItemCount(dm.Item.RowId) > 0)
                    return true;
            }
            return false;
        }

        internal static int GetGilCount()
        {
            var inv = InventoryManager.Instance();
            return inv != null ? inv->GetInventoryItemCount(1) : 0;
        }

        internal static int GetNPCRepairPrice(bool includeAllGear = false)
        {
            long output = 0;
            var invManager = InventoryManager.Instance();
            if (invManager == null) return 0;

            var priceSheet = Svc.Data.GetExcelSheet<ItemRepairPrice>();
            if (priceSheet == null) return 0;

            var containers = includeAllGear ? AllGearContainers : [InventoryType.EquippedItems];
            foreach (var invType in containers)
            {
                var container = invManager->GetInventoryContainer(invType);
                if (container == null || !container->IsLoaded) continue;

                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && item->ItemId > 0)
                    {
                        if (!LuminaSheets.ItemSheet.TryGetValue(item->ItemId, out var sheetItem) || sheetItem.ClassJobRepair.RowId == 0)
                            continue;

                        double actualCond = Math.Round(item->Condition / 300.0, 2);
                        if (actualCond < 100)
                        {
                            var lvl = sheetItem.LevelEquip;
                            var condDif = (100.0 - actualCond) / 100.0;
                            if (priceSheet.TryGetRow(lvl, out var priceRow))
                            {
                                var price = Math.Round(priceRow.Unknown0 * condDif, 0, MidpointRounding.ToPositiveInfinity);
                                output += (long)price;
                            }
                        }
                    }
                }
            }

            return (int)Math.Min(output, int.MaxValue);
        }

        internal static int GetMinEquippedPercent()
        {
            var invManager = InventoryManager.Instance();
            if (invManager == null) return 100;

            ushort ret = ushort.MaxValue;
            var equipment = invManager->GetInventoryContainer(InventoryType.EquippedItems);
            if (equipment == null) return 100;

            for (var i = 0; i < equipment->Size; i++)
            {
                var item = equipment->GetInventorySlot(i);
                if (item != null && item->ItemId > 0)
                {
                    if (item->Condition < ret) ret = item->Condition;
                }
            }
            return ret == ushort.MaxValue ? 100 : (int)Math.Floor((double)ret / 300);
        }

        internal static bool AnyGearNeedsRepair(int belowPercent = 100)
        {
            var invManager = InventoryManager.Instance();
            if (invManager == null) return false;

            foreach (var invType in AllGearContainers)
            {
                var container = invManager->GetInventoryContainer(invType);
                if (container == null || !container->IsLoaded) continue;

                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && item->ItemId > 0)
                    {
                        if (!LuminaSheets.ItemSheet.TryGetValue(item->ItemId, out var sheetItem) || sheetItem.ClassJobRepair.RowId == 0)
                            continue;

                        if (item->Condition / 300 < belowPercent)
                            return true;
                    }
                }
            }

            return false;
        }

        internal static bool CanRepairAny(int repairPercent = 0)
        {
            var invManager = InventoryManager.Instance();
            if (invManager == null) return false;

            var equipment = invManager->GetInventoryContainer(InventoryType.EquippedItems);
            if (equipment == null) return false;

            for (var i = 0; i < equipment->Size; i++)
            {
                var item = equipment->GetInventorySlot(i);
                if (item != null && item->ItemId > 0)
                {
                    if (CanRepairItem(item->ItemId) && item->Condition / 300 < (repairPercent > 0 ? repairPercent : 100))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        internal static bool CanRepairItem(uint ItemId)
        {
            if (!LuminaSheets.ItemSheet.TryGetValue(ItemId, out var item))
                return false;

            if (item.ClassJobRepair.RowId > 0)
            {
                var actualJob = (Job)(item.ClassJobRepair.RowId);
                var repairItem = item.ItemRepair.Value.Item;

                if (!HasDarkMatterOrBetter(repairItem.RowId))
                    return false;

                var jobLevel = CharacterInfo.JobLevel(actualJob);
                if (Math.Max(item.LevelEquip - 10, 1) <= jobLevel)
                    return true;
            }

            return false;
        }

        internal static bool IsRepairNpc(uint baseId)
        {
            if (baseId == 0) return false;

            var enpcSheet = Svc.Data.Excel.GetSheet<ENpcBase>();
            if (enpcSheet != null && enpcSheet.TryGetRow(baseId, out var enpcBase))
            {
                if (enpcBase.ENpcData.Any(x => x.RowId == RepairShopHandlerId))
                    return true;

                var topicSheet = Svc.Data.Excel.GetSheet<TopicSelect>();
                if (topicSheet != null)
                {
                    foreach (var dataRef in enpcBase.ENpcData)
                    {
                        if (dataRef.RowId != 0 && topicSheet.TryGetRow(dataRef.RowId, out var topic))
                        {
                            if (topic.Shop.Any(s => s.RowId == RepairShopHandlerId))
                                return true;
                        }
                    }
                }
            }

            var resSheet = Svc.Data.Excel.GetSheet<ENpcResident>();
            if (resSheet != null && resSheet.TryGetRow(baseId, out var res))
            {
                var singular = res.Singular.ToString();
                var title = res.Title.ToString();
                if (singular.Contains("Mender", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Mender", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Repairs", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<(uint BaseId, Vector3 Position)> GetStaticZoneMenders(uint territoryId)
        {
            if (ZoneMenderCache.TryGetValue(territoryId, out var cached))
                return cached;

            var list = new List<(uint BaseId, Vector3 Position)>();
            try
            {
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
                                    if (inst.AssetType == LayerEntryType.EventNPC &&
                                        inst.Object is LayerCommon.ENPCInstanceObject enpcObj)
                                    {
                                        var baseId = enpcObj.ParentData.ParentData.BaseId;
                                        if (baseId != 0 && IsRepairNpc(baseId))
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

            ZoneMenderCache[territoryId] = list;
            return list;
        }

        private static (uint BaseId, int ApproxX, int ApproxZ) MakeBlacklistKey(uint baseId, Vector3 pos) =>
            (baseId, (int)MathF.Round(pos.X / 2f), (int)MathF.Round(pos.Z / 2f));

        private static bool IsBlacklisted(uint baseId, Vector3 pos)
        {
            var key = MakeBlacklistKey(baseId, pos);
            if (UnreachableMenders.TryGetValue(key, out var until))
            {
                if (DateTime.Now < until)
                    return true;
                UnreachableMenders.Remove(key);
            }
            return false;
        }

        private static void BlacklistMender(uint baseId, Vector3 pos)
        {
            var key = MakeBlacklistKey(baseId, pos);
            UnreachableMenders[key] = DateTime.Now.AddMinutes(5);
            Svc.Log.Warning($"[Auto-Mender] Temporarily skipping unreachable Mender {baseId} at {pos} for 5 minutes.");
        }

        internal static bool TryFindNearestMenderInZone(out uint bestBaseId, out Vector3 bestPos, out float bestDistance)
        {
            bestBaseId = 0;
            bestPos = default;
            bestDistance = float.MaxValue;

            if (Svc.Objects.LocalPlayer == null) return false;

            var playerPos = Svc.Objects.LocalPlayer.Position;
            var candidates = new List<(uint BaseId, Vector3 Pos, bool FromLiveObject)>();

            foreach (var obj in Svc.Objects)
            {
                if (obj.ObjectKind != ObjectKind.EventNpc) continue;
                if (!obj.IsTargetable()) continue;
                if (!IsRepairNpc(obj.BaseId)) continue;
                if (IsBlacklisted(obj.BaseId, obj.Position)) continue;

                candidates.Add((obj.BaseId, obj.Position, true));
            }

            var staticMenders = GetStaticZoneMenders(Svc.ClientState.TerritoryType);
            foreach (var sm in staticMenders)
            {
                if (IsBlacklisted(sm.BaseId, sm.Position)) continue;
                bool alreadyPresent = candidates.Any(c => c.BaseId == sm.BaseId && Vector3.Distance(c.Pos, sm.Position) < 5f);
                if (!alreadyPresent)
                    candidates.Add((sm.BaseId, sm.Position, false));
            }

            if (candidates.Count == 0)
                return false;

            var ordered = candidates
                .OrderBy(c => Vector3.Distance(playerPos, c.Pos))
                .ToList();

            if (NavmeshIPC.IsEnabled && NavmeshIPC.IsReady())
            {
                foreach (var c in ordered)
                {
                    if (Vector3.Distance(playerPos, c.Pos) <= 6.5f || NavmeshIPC.NearestPointReachable(c.Pos, 6f, 6f) != null)
                    {
                        bestBaseId = c.BaseId;
                        bestPos = c.Pos;
                        bestDistance = Vector3.Distance(playerPos, c.Pos);
                        return true;
                    }
                }
            }

            bestBaseId = ordered[0].BaseId;
            bestPos = ordered[0].Pos;
            bestDistance = Vector3.Distance(playerPos, ordered[0].Pos);
            return true;
        }

        private static IGameObject? GetLoadedMender(uint baseId, Vector3 expectedPos)
        {
            if (Svc.Objects.LocalPlayer == null) return null;

            IGameObject? best = null;
            float bestDist = float.MaxValue;
            foreach (var obj in Svc.Objects)
            {
                if (obj.ObjectKind != ObjectKind.EventNpc) continue;
                if (!obj.IsTargetable()) continue;
                if (baseId != 0 && obj.BaseId != baseId && !IsRepairNpc(obj.BaseId)) continue;
                if (baseId == 0 && !IsRepairNpc(obj.BaseId)) continue;

                var d = Vector3.Distance(obj.Position, expectedPos);
                if (d < 25f && d < bestDist)
                {
                    best = obj;
                    bestDist = d;
                }
            }

            return best;
        }

        internal static bool RepairNPCNearby(out IGameObject? npc)
        {
            npc = null;
            if (Svc.Objects.LocalPlayer != null)
            {
                IGameObject? closest = null;
                float closestDist = 6.8f;

                foreach (var obj in Svc.Objects.Where(x => x.ObjectKind == ObjectKind.EventNpc))
                {
                    if (!obj.IsTargetable()) continue;
                    if (IsRepairNpc(obj.BaseId))
                    {
                        var npcDistance = Vector3.Distance(obj.Position, Svc.Objects.LocalPlayer.Position);
                        if (npcDistance <= closestDist && MathF.Abs(obj.Position.Y - Svc.Objects.LocalPlayer.Position.Y) <= 3.5f)
                        {
                            closest = obj;
                            closestDist = npcDistance;
                        }
                    }
                }

                if (closest != null)
                {
                    npc = closest;
                    return true;
                }
            }
            return false;
        }

        internal static bool CanUseMenderRepair()
        {
            int equippedCost = GetNPCRepairPrice(false);
            if (GetGilCount() < equippedCost)
                return false;

            if (RepairNPCNearby(out _))
                return true;

            if (P.Config.AutoMoveToMender && NavmeshIPC.IsEnabled && TryFindNearestMenderInZone(out _, out _, out _))
                return true;

            return false;
        }

        internal static bool ShouldTriggerRepair(int repairPercent)
        {
            if (IsBusyWithMender)
                return true;

            if (GetMinEquippedPercent() >= repairPercent)
                return false;

            return CanUseMenderRepair() || CanRepairAny(repairPercent);
        }

        internal static bool RepairWindowOpen()
        {
            return TryGetAddonByName<AddonRepair>("Repair", out var repairAddon) && repairAddon->AtkUnitBase.IsVisible;
        }

        private static bool TrySelectRepairDialogOption(uint npcBaseId)
        {
            if (TryGetAddonByName<AddonSelectIconString>("SelectIconString", out var addonSelectIconString) &&
                IsAddonReady(&addonSelectIconString->AtkUnitBase))
            {
                var master = new AddonMaster.SelectIconString((IntPtr)addonSelectIconString);
                foreach (var entry in master.Entries)
                {
                    if (RepairMenuKeywords.Any(k => entry.Text.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        entry.Select();
                        return true;
                    }
                }

                if (npcBaseId != 0 && Svc.Data.Excel.GetSheet<ENpcBase>().TryGetRow(npcBaseId, out var enpcRow))
                {
                    var index = GenericHelpers.IndexOf(enpcRow.ENpcData, x => x.RowId == RepairShopHandlerId);
                    if (index >= 0)
                    {
                        Callback.Fire(&addonSelectIconString->AtkUnitBase, true, index);
                        return true;
                    }
                }
            }

            if (TryGetAddonByName<AddonSelectString>("SelectString", out var addonSelectString) &&
                IsAddonReady(&addonSelectString->AtkUnitBase))
            {
                var master = new AddonMaster.SelectString((IntPtr)addonSelectString);
                foreach (var entry in master.Entries)
                {
                    if (RepairMenuKeywords.Any(k => entry.Text.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        entry.Select();
                        return true;
                    }
                }
            }

            return false;
        }

        internal static bool InteractWithRepairNPC()
        {
            if (RepairNPCNearby(out IGameObject? npc) && npc != null)
            {
                Svc.Targets.Target = npc;
                TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)npc.Address, false);
                TrySelectRepairDialogOption(npc.BaseId);

                if (RepairWindowOpen())
                    return true;
            }
            return false;
        }

        private static bool ProcessMenderStateMachine(int repairPercent)
        {
            if (Svc.Objects.LocalPlayer == null)
                return false;

            var playerPos = Svc.Objects.LocalPlayer.Position;

            switch (_menderState)
            {
                case MenderNavState.MovingToMender:
                {
                    var liveNpc = GetLoadedMender(_targetNpcBaseId, _targetPosition);
                    if (liveNpc != null)
                        _targetPosition = liveNpc.Position;

                    float dist = Vector3.Distance(playerPos, _targetPosition);
                    float dy = MathF.Abs(playerPos.Y - _targetPosition.Y);

                    if (liveNpc != null && liveNpc.IsTargetable() && dist <= 4.8f && dy <= 3.5f)
                    {
                        NavmeshIPC.Stop();
                        _menderState = MenderNavState.InteractingWithMender;
                        _stateStartTime = DateTime.Now;
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(300);
                        StatusText = "Opening Mender repair menu...";
                        return false;
                    }

                    if (!NavmeshIPC.IsReady())
                    {
                        float prog = NavmeshIPC.GetBuildProgress();
                        StatusText = prog >= 0 ? $"Building navmesh ({prog * 100f:F0}%)..." : "Waiting for vnavmesh...";
                        if ((DateTime.Now - _stateStartTime).TotalSeconds > 60)
                        {
                            DuoLog.Warning("[Auto-Mender] vnavmesh did not become ready in time.");
                            AbortMenderNavigation();
                        }
                        return false;
                    }

                    StatusText = $"Walking to Mender ({dist:F1}y)...";

                    if ((DateTime.Now - _lastProgressTime).TotalSeconds >= 6.0)
                    {
                        if (!NavmeshIPC.PathfindInProgress() && (_lastRecordedDistance - dist) < 1.2f)
                        {
                            NavmeshIPC.Stop();
                            BlacklistMender(_targetNpcBaseId, _targetPosition);

                            if (TryFindNearestMenderInZone(out var nextId, out var nextPos, out var nextDist))
                            {
                                _targetNpcBaseId = nextId;
                                _targetPosition = nextPos;
                                _stateStartTime = DateTime.Now;
                                _lastProgressTime = DateTime.Now;
                                _lastRecordedDistance = nextDist;
                                DuoLog.Information($"[Auto-Mender] Switching to alternate Mender ({nextDist:F1}y away)...");
                                return false;
                            }

                            DuoLog.Warning("[Auto-Mender] Could not reach any Mender in this zone.");
                            if (_hasOrigin && Vector3.Distance(playerPos, _originPosition) > 2.5f)
                            {
                                _menderState = MenderNavState.ReturningToOrigin;
                                _stateStartTime = DateTime.Now;
                                _lastProgressTime = DateTime.Now;
                                _lastRecordedDistance = Vector3.Distance(playerPos, _originPosition);
                                return false;
                            }

                            AbortMenderNavigation();
                            return false;
                        }

                        _lastRecordedDistance = dist;
                        _lastProgressTime = DateTime.Now;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 120)
                    {
                        NavmeshIPC.Stop();
                        BlacklistMender(_targetNpcBaseId, _targetPosition);
                        AbortMenderNavigation();
                        return false;
                    }

                    if (DateTime.Now >= _nextActionThrottle && !NavmeshIPC.IsRunning() && !NavmeshIPC.PathfindInProgress())
                    {
                        if (!NavmeshIPC.MoveCloseTo(_targetPosition, false, 3.2f))
                        {
                            var nearestPt = NavmeshIPC.NearestPoint(_targetPosition, 5f, 5f);
                            if (nearestPt.HasValue)
                                NavmeshIPC.MoveTo(nearestPt.Value, false);
                            else
                                NavmeshIPC.MoveTo(_targetPosition, false);
                        }
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(1200);
                    }

                    return false;
                }

                case MenderNavState.InteractingWithMender:
                {
                    StatusText = "Opening Mender repair menu...";

                    if (RepairWindowOpen())
                    {
                        _menderState = MenderNavState.RepairingAtMender;
                        _stateStartTime = DateTime.Now;
                        _repairClickedAtLeastOnce = false;
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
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

                    if (TryGetAddonByName<AddonTalk>("Talk", out var talkAddon) && talkAddon->AtkUnitBase.IsVisible)
                    {
                        new AddonMaster.Talk((IntPtr)talkAddon).Click();
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
                        return false;
                    }

                    if (TrySelectRepairDialogOption(_targetNpcBaseId))
                    {
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(450);
                        return false;
                    }

                    var liveNpc = GetLoadedMender(_targetNpcBaseId, _targetPosition);
                    if (liveNpc != null)
                    {
                        float dist = Vector3.Distance(playerPos, liveNpc.Position);
                        if (dist > 6.5f && P.Config.AutoMoveToMender && NavmeshIPC.IsEnabled)
                        {
                            _targetPosition = liveNpc.Position;
                            _menderState = MenderNavState.MovingToMender;
                            _stateStartTime = DateTime.Now;
                            _lastProgressTime = DateTime.Now;
                            _lastRecordedDistance = dist;
                            return false;
                        }

                        Svc.Targets.Target = liveNpc;
                        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)liveNpc.Address, false);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(800);
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 20)
                    {
                        BlacklistMender(_targetNpcBaseId, _targetPosition);
                        AbortMenderNavigation();
                    }

                    return false;
                }

                case MenderNavState.RepairingAtMender:
                {
                    StatusText = "Repairing gear at Mender...";

                    if (Svc.Condition[ConditionFlag.Occupied39])
                        return false;

                    if (DateTime.Now < _nextActionThrottle)
                        return false;

                    if (TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var yesNoAddon) &&
                        IsAddonReady(&yesNoAddon->AtkUnitBase) &&
                        yesNoAddon->YesButton != null &&
                        yesNoAddon->YesButton->IsEnabled)
                    {
                        new AddonMaster.SelectYesno((IntPtr)yesNoAddon).Yes();
                        _repairClickedAtLeastOnce = true;
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(600);
                        return false;
                    }

                    bool wantAllGear = P.Config.RepairAllGearAtMender && GetGilCount() >= GetNPCRepairPrice(true);
                    bool equippedRepaired = GetMinEquippedPercent() >= 99;
                    bool allRepaired = !wantAllGear || !AnyGearNeedsRepair(99);

                    if ((_repairClickedAtLeastOnce && equippedRepaired && allRepaired) || (equippedRepaired && allRepaired))
                    {
                        _menderState = MenderNavState.ClosingRepairWindow;
                        _stateStartTime = DateTime.Now;
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
                        return false;
                    }

                    if (TryGetAddonByName<AddonRepair>("Repair", out var repairAddon) && IsAddonReady(&repairAddon->AtkUnitBase))
                    {
                        if (wantAllGear && AnyGearNeedsRepair(99))
                        {
                            Callback.Fire(&repairAddon->AtkUnitBase, true, 1);
                            _repairClickedAtLeastOnce = true;
                            _nextActionThrottle = DateTime.Now.AddMilliseconds(800);
                            return false;
                        }

                        if (repairAddon->RepairAllButton != null && repairAddon->RepairAllButton->IsEnabled && GetGilCount() >= GetNPCRepairPrice(false))
                        {
                            new AddonMaster.Repair((IntPtr)repairAddon).RepairAll();
                            _repairClickedAtLeastOnce = true;
                            _nextActionThrottle = DateTime.Now.AddMilliseconds(800);
                            return false;
                        }

                        if (repairAddon->RepairAllButton != null && !repairAddon->RepairAllButton->IsEnabled && GetMinEquippedPercent() >= repairPercent)
                        {
                            _menderState = MenderNavState.ClosingRepairWindow;
                            _stateStartTime = DateTime.Now;
                            _nextActionThrottle = DateTime.Now.AddMilliseconds(250);
                            return false;
                        }
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 20)
                    {
                        _menderState = MenderNavState.ClosingRepairWindow;
                        _stateStartTime = DateTime.Now;
                    }

                    return false;
                }

                case MenderNavState.ClosingRepairWindow:
                {
                    StatusText = "Closing repair menu...";

                    if (DateTime.Now < _nextActionThrottle)
                        return false;

                    if (TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var yesNo) && yesNo->AtkUnitBase.IsVisible)
                    {
                        Callback.Fire(&yesNo->AtkUnitBase, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(300);
                        return false;
                    }

                    if (TryGetAddonByName<AddonRepair>("Repair", out var repairAddon) && repairAddon->AtkUnitBase.IsVisible)
                    {
                        Callback.Fire(&repairAddon->AtkUnitBase, true, -1);
                        _nextActionThrottle = DateTime.Now.AddMilliseconds(400);
                        return false;
                    }

                    if (PreCrafting.Occupied() && (DateTime.Now - _stateStartTime).TotalSeconds < 5)
                        return false;

                    YesAlready.Unlock();

                    if (_hasOrigin &&
                        P.Config.ReturnAfterMenderRepair &&
                        NavmeshIPC.IsEnabled &&
                        Svc.ClientState.TerritoryType == _originTerritory &&
                        Vector3.Distance(playerPos, _originPosition) > 2.5f)
                    {
                        float retDist = Vector3.Distance(playerPos, _originPosition);
                        _menderState = MenderNavState.ReturningToOrigin;
                        _stateStartTime = DateTime.Now;
                        _lastProgressTime = DateTime.Now;
                        _lastRecordedDistance = retDist;
                        _nextActionThrottle = DateTime.Now;
                        DuoLog.Information($"[Auto-Mender] Repair finished (100%). Returning to crafting spot ({retDist:F1}y)...");
                        return false;
                    }

                    _menderState = MenderNavState.Idle;
                    _hasOrigin = false;
                    StatusText = string.Empty;
                    _nextRetry = DateTime.Now.AddMilliseconds(400);
                    DuoLog.Information("[Auto-Mender] Repair finished! Resuming crafting.");
                    return true;
                }

                case MenderNavState.ReturningToOrigin:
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

                        _menderState = MenderNavState.Idle;
                        _hasOrigin = false;
                        StatusText = string.Empty;
                        _nextRetry = DateTime.Now.AddMilliseconds(350);
                        DuoLog.Information("[Auto-Mender] Returned to crafting spot. Resuming crafting!");
                        return true;
                    }

                    if ((DateTime.Now - _lastProgressTime).TotalSeconds >= 6.0)
                    {
                        if (!NavmeshIPC.PathfindInProgress() && !NavmeshIPC.IsRunning() && dist <= 5.5f)
                        {
                            NavmeshIPC.Stop();
                            _menderState = MenderNavState.Idle;
                            _hasOrigin = false;
                            StatusText = string.Empty;
                            _nextRetry = DateTime.Now.AddMilliseconds(350);
                            return true;
                        }

                        if (!NavmeshIPC.PathfindInProgress() && (_lastRecordedDistance - dist) < 1.0f && (DateTime.Now - _stateStartTime).TotalSeconds > 12)
                        {
                            NavmeshIPC.Stop();
                            _menderState = MenderNavState.Idle;
                            _hasOrigin = false;
                            StatusText = string.Empty;
                            DuoLog.Warning("[Auto-Mender] Stopped near crafting spot; resuming crafting here.");
                            return true;
                        }

                        _lastRecordedDistance = dist;
                        _lastProgressTime = DateTime.Now;
                    }

                    if ((DateTime.Now - _stateStartTime).TotalSeconds > 90)
                    {
                        NavmeshIPC.Stop();
                        _menderState = MenderNavState.Idle;
                        _hasOrigin = false;
                        StatusText = string.Empty;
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

        internal static bool ProcessRepair(NewCraftingList? CraftingList = null)
        {
            int repairPercent = CraftingList != null
                ? (CraftingList.Repair ? CraftingList.RepairPercent : P.Config.DefaultListRepairPercent)
                : P.Config.RepairPercent;

            if (_menderState != MenderNavState.Idle)
            {
                if (Crafting.CurState != Crafting.State.IdleNormal ||
                    Svc.Condition[ConditionFlag.Crafting] ||
                    Svc.Condition[ConditionFlag.PreparingToCraft])
                {
                    return false;
                }

                return ProcessMenderStateMachine(repairPercent);
            }

            if (GetMinEquippedPercent() >= repairPercent)
            {
                if (TryGetAddonByName<AddonRepair>("Repair", out var r) && r->AtkUnitBase.IsVisible)
                {
                    if (DateTime.Now < _nextRetry) return false;
                    if (r->RepairAllButton != null && !r->RepairAllButton->IsEnabled)
                    {
                        if (DebugTab.Debug) Svc.Log.Verbose("Closing repair window");
                        r->Close(true);
                    }
                    _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                    return false;
                }
                return true;
            }

            if (DateTime.Now < _nextRetry) return false;

            // Must stand up out of Crafting Stance before repairing or navigating to a Mender
            if (Crafting.CurState != Crafting.State.IdleNormal ||
                Svc.Condition[ConditionFlag.Crafting] ||
                Svc.Condition[ConditionFlag.PreparingToCraft])
            {
                return false;
            }

            // Prefer Mender NPC (nearby or via vnavmesh navigation) when configured or when Dark Matter is unavailable
            bool preferMender = P.Config.AutoMoveToMender || P.Config.PrioritizeRepairNPC || !CanRepairAny(repairPercent);
            if (preferMender && GetGilCount() >= GetNPCRepairPrice(false))
            {
                if (RepairNPCNearby(out var nearNpc) && nearNpc != null)
                {
                    YesAlready.Lock();
                    _targetNpcBaseId = nearNpc.BaseId;
                    _targetPosition = nearNpc.Position;
                    _hasOrigin = false;
                    _repairClickedAtLeastOnce = false;
                    _stateStartTime = DateTime.Now;
                    _nextActionThrottle = DateTime.Now;
                    _menderState = MenderNavState.InteractingWithMender;
                    StatusText = "Opening nearby Mender repair menu...";
                    return false;
                }

                if (P.Config.AutoMoveToMender && NavmeshIPC.IsEnabled && TryFindNearestMenderInZone(out var menderId, out var menderPos, out var menderDist))
                {
                    YesAlready.Lock();
                    _originPosition = Svc.Objects.LocalPlayer!.Position;
                    _originTerritory = Svc.ClientState.TerritoryType;
                    _hasOrigin = P.Config.ReturnAfterMenderRepair;
                    _targetNpcBaseId = menderId;
                    _targetPosition = menderPos;
                    _repairClickedAtLeastOnce = false;
                    _stateStartTime = DateTime.Now;
                    _lastProgressTime = DateTime.Now;
                    _lastRecordedDistance = menderDist;
                    _nextActionThrottle = DateTime.Now;
                    _menderState = MenderNavState.MovingToMender;
                    StatusText = $"Walking to Mender ({menderDist:F1}y)...";
                    DuoLog.Information($"[Auto-Mender] Gear durability at {GetMinEquippedPercent()}% (< {repairPercent}%). Walking to nearest Mender ({menderDist:F1}y away)...");
                    return false;
                }
            }

            // Self-repair fallback (Dark Matter)
            if (TryGetAddonByName<AddonRepair>("Repair", out var repairAddon) && repairAddon->AtkUnitBase.IsVisible && repairAddon->RepairAllButton != null)
            {
                if (!repairAddon->RepairAllButton->IsEnabled)
                {
                    repairAddon->Close(true);
                    _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                    return false;
                }

                var talkingToNPC = Svc.Condition[ConditionFlag.OccupiedInQuestEvent];
                if (repairAddon->RepairAllButton->IsEnabled && (!Svc.Condition[ConditionFlag.Occupied39] || talkingToNPC))
                {
                    ConfirmYesNo();
                    Repair();
                }
                _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                return false;
            }

            if (CanRepairAny(repairPercent))
            {
                if (!PreCrafting.Occupied() && !RepairWindowOpen())
                {
                    ActionManagerEx.UseRepair();
                }
                _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                return false;
            }

            if (Endurance.Enable && P.Config.DisableEnduranceNoRepair)
            {
                Endurance.ToggleEndurance(false);
                DuoLog.Warning("Endurance has stopped due to being unable to repair.");
                _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                return false;
            }

            if (CraftingListUI.Processing && P.Config.DisableListsNoRepair)
            {
                CraftingListFunctions.Paused = true;
                DuoLog.Warning("List has been paused due to being unable to repair.");
                _nextRetry = DateTime.Now.Add(TimeSpan.FromMilliseconds(1000));
                return false;
            }

            return true;
        }
    }
}
