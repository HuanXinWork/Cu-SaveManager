using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CasualtiesUnknown.SaveManager
{
    /// <summary>读档最前置补丁（Priority 800）：恢复存档角色，并在非联机会话下按当前单机存档与 sidecar 准备世界状态。</summary>
    [HarmonyPatch(typeof(PreRunScript), "LoadRun")]
    internal static class ContinueGameLoadPatch
    {
        private static readonly FieldInfo StartedLoadingField = AccessTools.Field(typeof(PreRunScript), "startedLoading");

        internal static bool IsStartedLoading(PreRunScript instance)
            => instance != null && StartedLoadingField?.GetValue(instance) is bool v && v;

        internal static void SetStartedLoading(PreRunScript instance, bool value)
        {
            if (instance != null) StartedLoadingField?.SetValue(instance, value);
        }

        internal static bool IsTutorialIncomplete()
            => PlayerPrefs.GetInt("didbasiccourse", 0) == 0;

        internal static bool ShouldDeferToVanillaGate(PreRunScript instance)
            => instance != null && (IsStartedLoading(instance) || IsTutorialIncomplete());

        internal static bool HasSingleplayerSave(string explicitFileName = null)
        {
            if (!string.IsNullOrEmpty(explicitFileName) && File.Exists(explicitFileName)) return true;
            string qolPath = QolBridge.GetCurrentSaveFilePath();
            return (!string.IsNullOrEmpty(qolPath) && File.Exists(qolPath)) || SaveStore.CurrentSaveExists();
        }

        // 必须标在方法而非类上以规避 0Harmony 2.9.0 Merge 静默丢弃类级优先级，确保先于其他读档前缀完成角色与单机世界准备。
        // 游戏 1.1.0 将 PreRunScript.LoadRun 改为 LoadRun(string fileName, int charLoad)，通过 __0 与 ref __1 对齐实际目标存档与角色参数。
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(PreRunScript __instance, string __0, ref int __1)
        {
            if (ShouldDeferToVanillaGate(__instance)) return;

            try
            {
                bool mpRunning = MultiplayerBridge.IsMultiplayerRunning();
                string targetSave = mpRunning
                    ? PlayerCharacterBridge.ResolveCurrentSavePath()
                    : (!string.IsNullOrEmpty(__0) && File.Exists(__0)
                        ? __0
                        : SaveStore.ResolveActiveSingleplayerSavePath());

                ModLog.Flow("LoadRun", "01", "入口 mpPresent=" + MultiplayerBridge.IsModPresent()
                    + " mpEnabled=" + MultiplayerBridge.IsMultiplayerEnabled()
                    + " mpRunning=" + mpRunning
                    + " mpServer=" + MultiplayerBridge.IsServer()
                    + " argFile=" + (__0 ?? "<null>")
                    + " argChar=" + __1
                    + " target=" + (targetSave ?? "<none>")
                    + " mpSave=" + MpSaveLocator.HasMpSave()
                    + " mpLocal=" + (MpSaveLocator.ResolveLocalPlayerSavePath() ?? "<none>"));

                int? resolvedChar = PlayerCharacterBridge.Apply(targetSave, __instance);
                if (resolvedChar.HasValue)
                {
                    // 原方法体会执行 characterSelected = charLoad，必须同步写回 __1 防止角色被覆盖。
                    __1 = resolvedChar.Value;
                }

                if (mpRunning)
                {
                    ModLog.Flow("LoadRun", "02", "联机会话运行中 → 跳过单机世界准备");
                    return;
                }

                if (string.IsNullOrEmpty(targetSave) || !File.Exists(targetSave))
                {
                    ModLog.Flow("LoadRun", "03", "没有可用单机存档 → 跳过单机世界准备");
                    return;
                }

                (Plugin.SharedStore ?? new SaveStore()).PrepareSaveForContinue(targetSave);
                ModLog.Flow("LoadRun", "04", "单机世界准备完成 target=" + targetSave);
            }
            catch (Exception ex)
            {
                ModLog.Warning($"ContinueGameLoadPatch 失败：{ex}");
            }
        }
    }
}
