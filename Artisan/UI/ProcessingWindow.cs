using Artisan.Autocraft;
using Artisan.CraftingLists;
using Artisan.GameInterop;
using Artisan.RawInformation;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Windowing;
using ECommons.DalamudServices;
using ECommons.ImGuiMethods;
using Dalamud.Bindings.ImGui;
using System;

namespace Artisan.UI
{
    internal class ProcessingWindow : Window
    {
        public ProcessingWindow() : base("Processing List###ProcessingList", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
        {
            IsOpen = true;
            ShowCloseButton = false;
            RespectCloseHotkey = false;
            SizeCondition = ImGuiCond.Appearing;
        }

        public override bool DrawConditions()
        {
            return CraftingListUI.Processing || BellCycleManager.AfkModeActive;
        }

        public override void PreDraw()
        {
            if (!P.Config.DisableTheme)
            {
                P.Style.Push();
                P.StylePushed = true;
            }
        }

        public override void PostDraw()
        {
            if (P.StylePushed)
            {
                P.Style.Pop();
                P.StylePushed = false;
            }
        }

        public unsafe override void Draw()
        {
            try
            {
                if (CraftingListUI.Processing)
                {
                    CraftingListFunctions.ProcessList(CraftingListUI.selectedList);

                    ImGui.Text($"Now Processing: {CraftingListUI.selectedList.Name}");
                    ImGui.Separator();
                    ImGui.Spacing();
                    if (CraftingListUI.CurrentProcessedItem != 0)
                    {
                        ImGuiEx.TextV($"Crafting: {LuminaSheets.RecipeSheet[CraftingListUI.CurrentProcessedItem].ItemResult.Value.Name.ToDalamudString().ToString()}");
                        ImGuiEx.TextV($"Current Item Progress: {CraftingListUI.CurrentProcessedItemCount} / {CraftingListUI.CurrentProcessedItemListCount}");
                        ImGuiEx.TextV($"Overall List Progress: {CraftingListFunctions.CurrentIndex + 1} / {CraftingListUI.selectedList.ExpandedList.Count}");

                        string duration = CraftingListFunctions.ListEndTime == TimeSpan.Zero ? "Unknown" : string.Format("{0:D2}d {1:D2}h {2:D2}m {3:D2}s", CraftingListFunctions.ListEndTime.Days, CraftingListFunctions.ListEndTime.Hours, CraftingListFunctions.ListEndTime.Minutes, CraftingListFunctions.ListEndTime.Seconds);
                        ImGuiEx.TextV($"Approximate Remaining Duration: {duration}");

                        if (P.Config.EnableHourlyBellCycle)
                        {
                            var nextBell = BellCycleManager.GetTimeUntilNextCycle();
                            ImGuiEx.TextV($"Next Bell Cycle (AutoRetainer + Restocky): {nextBell.Minutes:D2}m {nextBell.Seconds:D2}s");
                        }

                        if (!string.IsNullOrEmpty(RepairManager.StatusText))
                        {
                            ImGuiEx.TextV(ImGuiColors.DalamudYellow, $"Auto-Mender: {RepairManager.StatusText}");
                        }

                        if (!string.IsNullOrEmpty(BellCycleManager.StatusText))
                        {
                            ImGuiEx.TextV(ImGuiColors.DalamudYellow, $"Bell Cycle: {BellCycleManager.StatusText}");
                        }
                    }

                    if (!CraftingListFunctions.Paused)
                    {
                        if (ImGui.Button("Pause"))
                        {
                            CraftingListFunctions.Paused = true;
                            P.TM.Abort();
                            CraftingListFunctions.CLTM.Abort();
                            PreCrafting.Tasks.Clear();
                            RepairManager.AbortMenderNavigation();
                            BellCycleManager.AbortBellCycle();
                        }
                    }
                    else
                    {
                        if (ImGui.Button("Resume"))
                        {
                            if (Crafting.CurState is Crafting.State.IdleNormal or Crafting.State.IdleBetween)
                            {
                                var recipe = LuminaSheets.RecipeSheet[CraftingListUI.CurrentProcessedItem];
                                PreCrafting.Tasks.Add((() => PreCrafting.TaskSelectRecipe(recipe), default));
                            }

                            CraftingListFunctions.Paused = false;
                        }
                    }

                    ImGui.SameLine();
                    if (ImGui.Button("Cancel"))
                    {
                        CraftingListUI.Processing = false;
                        CraftingListFunctions.Paused = false;
                        BellCycleManager.AfkModeActive = false;
                        P.TM.Abort();
                        CraftingListFunctions.CLTM.Abort();
                        PreCrafting.Tasks.Clear();
                        RepairManager.AbortMenderNavigation();
                        BellCycleManager.AbortBellCycle();
                        Crafting.CraftFinished -= CraftingListUI.UpdateListTimer;
                    }

                    if (P.Config.EnableHourlyBellCycle && !BellCycleManager.IsBusy)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("Bell Now"))
                        {
                            BellCycleManager.TriggerNow();
                        }
                    }

                    if (P.Config.AutoMoveToMender && !RepairManager.IsBusyWithMender)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("Mender Now"))
                        {
                            RepairManager.TriggerMenderNow();
                        }
                    }
                }
                else if (BellCycleManager.AfkModeActive)
                {
                    ImGuiEx.Text(ImGuiColors.HealerGreen, "AFK Hourly Bell Mode Active (AutoRetainer + Restocky)");
                    ImGui.Separator();
                    ImGui.Spacing();

                    var nextBell = BellCycleManager.GetTimeUntilNextCycle();
                    ImGuiEx.TextV($"Next Summoning Bell Cycle: {(int)nextBell.TotalMinutes:D2}m {nextBell.Seconds:D2}s");

                    if (!string.IsNullOrEmpty(BellCycleManager.StatusText))
                    {
                        ImGuiEx.TextV(ImGuiColors.DalamudYellow, $"Status: {BellCycleManager.StatusText}");
                    }

                    if (!BellCycleManager.IsBusy)
                    {
                        if (ImGui.Button("Run Bell Now"))
                        {
                            BellCycleManager.TriggerNow();
                        }
                        ImGui.SameLine();
                    }

                    if (ImGui.Button("Stop AFK Bell Mode"))
                    {
                        BellCycleManager.AfkModeActive = false;
                        BellCycleManager.AbortBellCycle();
                    }
                }
            }
            catch (Exception ex)
            {
                Svc.Log.Debug($"ProcessingWindow error: {ex}");
            }
        }
    }
}
