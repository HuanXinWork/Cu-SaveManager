using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CasualtiesUnknown.SaveManager.Interop;
using HarmonyLib;

namespace CasualtiesUnknown.SaveManager
{
    /// <summary><c>SaveSystem.SaveGame</c> 后在 QoL 恢复层深与解析路径之后捕获 1.1.0 随机 Guid.sv 并写入 sidecar；跳过临时快照、QoL 自动存档与 QoL 槽位保存。</summary>
    [HarmonyPatch(typeof(SaveSystem), "SaveGame")]
    internal static class SaveGamePersistPositionPatch
    {
        private const string QolSaveMenuPatcherTypeName = "QoL_Unknown.SaveSaveMenuPatcher";

        private static int _qolSlotSaveDepth;
        private static bool _qolDoSaveGuarded;

        private struct SaveCaptureState
        {
            public bool IsSingleplayer;
            public Dictionary<string, long> BeforeFiles;
            public DateTime NotBeforeUtc;
        }

        internal static void ResetQolDoSaveGuard()
        {
            _qolDoSaveGuarded = false;
            _qolSlotSaveDepth = 0;
        }

        /// <summary>软依赖挂钩 QoL 1.1.8 SaveSaveMenuPatcher.DoSaveCore，避免 QoL 把临时 Guid.sv 移走为 slot_N.sv 后在根目录留下孤立 Guid.sv.json。</summary>
        internal static void TryInstallQolDoSaveGuard(Harmony harmony)
        {
            if (_qolDoSaveGuarded || harmony == null) return;
            try
            {
                Type patcherType = InteropBootstrap.Qol.TryResolveType(QolSaveMenuPatcherTypeName);
                if (patcherType == null) return;

                MethodInfo doSaveCore = InteropReflection.FindMethodByCount(patcherType, "DoSaveCore", 2);
                if (doSaveCore == null) return;

                Patches info = Harmony.GetPatchInfo(doSaveCore);
                bool hasPrefix = false;
                if (info?.Prefixes != null)
                {
                    foreach (Patch p in info.Prefixes)
                    {
                        if (p.owner == harmony.Id && p.PatchMethod?.Name == nameof(QolDoSaveCorePrefix))
                        {
                            hasPrefix = true;
                            break;
                        }
                    }
                }
                if (!hasPrefix)
                {
                    harmony.Patch(
                        doSaveCore,
                        prefix: new HarmonyMethod(typeof(SaveGamePersistPositionPatch), nameof(QolDoSaveCorePrefix)),
                        finalizer: new HarmonyMethod(typeof(SaveGamePersistPositionPatch), nameof(QolDoSaveCoreFinalizer)));
                }
                _qolDoSaveGuarded = true;
                ModLog.Debug("[SaveGamePersist] 已挂载 QoL SaveSaveMenuPatcher.DoSaveCore 守卫");
            }
            catch (Exception ex)
            {
                ModLog.Debug($"[SaveGamePersist] 挂载 QoL DoSaveCore 守卫失败：{ex.Message}");
            }
        }

        private static void QolDoSaveCorePrefix() => _qolSlotSaveDepth++;

        private static Exception QolDoSaveCoreFinalizer(Exception __exception)
        {
            if (_qolSlotSaveDepth > 0) _qolSlotSaveDepth--;
            return __exception;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(out SaveCaptureState __state)
        {
            bool sp = !MultiplayerBridge.IsMultiplayerRunning();
            __state = new SaveCaptureState
            {
                IsSingleplayer = sp,
                BeforeFiles = sp ? GameSaveBridge.SnapshotRootSvFiles() : null,
                NotBeforeUtc = DateTime.UtcNow.AddSeconds(-2.0),
            };
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyAfter("org.bepinex.plugins.qol.savesystem")]
        private static void Postfix(SaveCaptureState __state)
        {
            if (MultiplayerBridge.IsMultiplayerRunning() && !MultiplayerBridge.IsServer()) return;

            try
            {
                if (__state.IsSingleplayer)
                {
                    string writtenPath = GameSaveBridge.ResolveNewlyWrittenSv(__state.BeforeFiles, __state.NotBeforeUtc);
                    bool persistentUserSave = !GameSaveBridge.IsInternalSnapshotSave
                        && !QolBridge.IsAutosaveInProgress()
                        && _qolSlotSaveDepth <= 0;
                    GameSaveBridge.RecordSingleplayerSaveWritten(writtenPath, persistentUserSave);
                    if (!persistentUserSave || string.IsNullOrEmpty(writtenPath)) return;

                    SaveStore.SetPendingSaveExitWrittenPath(writtenPath);
                    (Plugin.SharedStore ?? new SaveStore()).PersistSingleplayerSaveSidecar(writtenPath);
                    return;
                }

                if (QolBridge.IsAutosaveInProgress()) return;
                (Plugin.SharedStore ?? new SaveStore()).PersistCurrentSaveForContinue();
            }
            catch (Exception ex)
            {
                ModLog.Warning($"SaveGamePersistPositionPatch 失败：{ex.Message}");
            }
        }
    }

    /// <summary>退回主菜单前（早于联机断线与 QoL 重置种子）为同局有效存档持久化最后坐标，并清理客机联机种子与会话缓存。</summary>
    [HarmonyPatch(typeof(PlayerCamera), "ToMainMenu")]
    internal static class ToMainMenuPersistPositionPatch
    {
        /// <summary>由「只退出不存档」路径在调用 ToMainMenu 期间置位，跳过本次 sidecar 坐标写盘，但保留会话缓存清理。</summary>
        internal static bool SuppressPersistOnExit;

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyBefore("CasualtiesMP")]
        private static void Prefix()
        {
            // 多人回档阶段一退回主菜单时，已还原的 mp_save 与待恢复标志不得被旧现场覆写或清空。
            if (PlayerCameraToMainMenuGuard.ShouldBlock() || MpRollbackController.ReturningToMenu) return;

            bool skipPersist = SuppressPersistOnExit;
            try
            {
                if (!skipPersist)
                {
                    if (MultiplayerBridge.IsMultiplayerRunning())
                    {
                        if (MultiplayerBridge.IsServer())
                        {
                            (Plugin.SharedStore ?? new SaveStore()).PersistCurrentSaveForContinue();
                        }
                    }
                    else if (TryResolveSingleplayerPersistTarget(out string spTarget))
                    {
                        (Plugin.SharedStore ?? new SaveStore()).PersistSingleplayerSaveSidecar(spTarget);
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Warning($"ToMainMenuPersistPositionPatch 失败：{ex.Message}");
            }
            finally
            {
                SuppressPersistOnExit = false;
                // 联机客机退回主菜单时清除被动接收的服务端固定种子状态，防止污染随后开启的单机对局。
                if (MultiplayerBridge.IsMultiplayerRunning() && !MultiplayerBridge.IsServer())
                {
                    SeededWorldEngine.Deactivate();
                }
                SaveStore.ClearSingleplayerSessionState();
                SaveStore.CleanupOrphanGuidSidecars();
                PendingLoadContext.ClearAll();
                QolBridge.RestoreInitialAutosaveState();
                MpPositionRestorer.CancelSession();
            }
        }

        private static bool TryResolveSingleplayerPersistTarget(out string targetPath)
        {
            targetPath = null;
            // 1.1.0 单机多存档下，仅持久化本局实际写盘的 Guid.sv（如 SaveAndExit / saveandquit），不保存退出时严禁误改任何历史存档的 sidecar。
            string runWritten = GameSaveBridge.LastWrittenInCurrentRun;
            if (!string.IsNullOrEmpty(runWritten) && File.Exists(runWritten))
            {
                targetPath = runWritten;
                return true;
            }
            return false;
        }
    }
}
