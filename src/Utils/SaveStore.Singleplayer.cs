using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace CasualtiesUnknown.SaveManager
{
    /// <summary>单机 1.1.0 多存档追踪、无污染回档暂存（CuSaveManager/pending_load.sv）与活动会话 sidecar 缓存。</summary>
    internal sealed partial class SaveStore
    {
        private static string _lastActiveSpSlotPath;
        private static SlotSidecar _activeSessionSidecar;
        private static string _pendingSaveExitWrittenPath;

        /// <summary>单机立即回档专用暂存路径，置于 CuSaveManager 子目录内避免污染原版 1.1.0 Saved Runs 列表。</summary>
        internal static string PendingLoadSavePath
            => Path.Combine(Application.persistentDataPath, "CuSaveManager", "pending_load.sv");

        internal static bool HasActiveSessionSidecar() => _activeSessionSidecar != null;

        internal static SlotSidecar GetActiveSessionSidecar() => _activeSessionSidecar;

        internal static void RecordActiveSingleplayerSlot(string slotFullPath, SlotSidecar sidecar)
        {
            if (!string.IsNullOrEmpty(slotFullPath))
            {
                try { _lastActiveSpSlotPath = Path.GetFullPath(slotFullPath); }
                catch { _lastActiveSpSlotPath = slotFullPath; }
            }
            if (sidecar != null && !IsEmptySidecar(sidecar))
            {
                _activeSessionSidecar = sidecar;
            }
        }

        internal static void SetPendingSaveExitWrittenPath(string path)
        {
            if (!string.IsNullOrEmpty(path)) _pendingSaveExitWrittenPath = path;
        }

        internal static string PeekPendingSaveExitWrittenPath()
            => !string.IsNullOrEmpty(_pendingSaveExitWrittenPath) && File.Exists(_pendingSaveExitWrittenPath)
                ? _pendingSaveExitWrittenPath
                : null;

        internal static void ClearSingleplayerSessionState()
        {
            _lastActiveSpSlotPath = null;
            _activeSessionSidecar = null;
            GameSaveBridge.ClearSessionWrittenSave();
            InvalidateRunIdCache();
        }

        /// <summary>解析当前单机生效存档路径：优先本局已落盘 Guid.sv / SaveSystem.runToLoad / 原版最新 *.sv，最后回退 save.sv。</summary>
        internal static string ResolveActiveSingleplayerSavePath()
        {
            string runWritten = GameSaveBridge.LastWrittenInCurrentRun;
            if (!string.IsNullOrEmpty(runWritten) && File.Exists(runWritten))
                return runWritten;

            if (!string.IsNullOrEmpty(SaveSystem.runToLoad) && File.Exists(SaveSystem.runToLoad))
                return SaveSystem.runToLoad;

            string qolCurrent = QolBridge.GetCurrentSaveFilePath();
            if (!string.IsNullOrEmpty(qolCurrent)
                && !PathsEqual(qolCurrent, GameSavePath)
                && File.Exists(qolCurrent))
            {
                return qolCurrent;
            }

            string newestVanilla = MpSaveLocator.FindNewestVanillaSingleplayerSave();
            if (!string.IsNullOrEmpty(newestVanilla) && File.Exists(newestVanilla))
                return newestVanilla;

            return GameSavePath;
        }

        /// <summary>TryLoadGame 消费并删除 pending_load.sv 后同步清理伴生 pending_load.sv.json，避免残留过期暂存元数据。</summary>
        internal static void CleanupConsumedPendingLoadSidecar()
        {
            try
            {
                string staged = PendingLoadSavePath;
                if (!File.Exists(staged))
                {
                    SlotSidecar.DeleteFor(staged);
                }
            }
            catch { }
        }

        /// <summary>清理 persistentDataPath 下主 .sv 已被游戏加载删去或被 QoL 移走后遗留的孤立 Guid.sv.json。</summary>
        internal static void CleanupOrphanGuidSidecars()
        {
            try
            {
                string root = Application.persistentDataPath;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;
                string[] jsons = Directory.GetFiles(root, "*.sv.json");
                for (int i = 0; i < jsons.Length; i++)
                {
                    string jsonPath = jsons[i];
                    string svPath = jsonPath.Substring(0, jsonPath.Length - ".json".Length);
                    if (!MpSaveLocator.IsGuidSingleplayerSaveFile(svPath)) continue;
                    if (!File.Exists(svPath))
                    {
                        try { File.Delete(jsonPath); } catch { }
                    }
                }
            }
            catch { }
        }

        /// <summary>按指定单机目标文件准备世界引擎、难度设置、层词条与待恢复坐标（兼容 1.1.0 LoadRun(fileName, charLoad)）。</summary>
        internal void PrepareSaveForContinue(string targetSavePath)
        {
            if (ShouldUseMpSave()) return;
            string activeSave = !string.IsNullOrEmpty(targetSavePath) && File.Exists(targetSavePath)
                ? targetSavePath
                : ResolveActiveSingleplayerSavePath();
            if (string.IsNullOrEmpty(activeSave) || !File.Exists(activeSave)) return;

            var sidecar = SlotSidecar.LoadOrEmpty(activeSave);
            if (IsEmptySidecar(sidecar)) sidecar = BuildFallbackCurrentSaveSidecar(activeSave);
            else FillMissingContinueFields(sidecar, activeSave);

            if (string.IsNullOrEmpty(sidecar.WorldEngine)) sidecar.WorldEngine = ResolveCurrentPreferredEngineName();
            sidecar.PosMode = WorldEngineArbiter.PositionMode;
            sidecar.FixedX = WorldEngineArbiter.FixedX;
            sidecar.FixedY = WorldEngineArbiter.FixedY;

            InvalidateRunIdCache();
            PrepareWorldForSlot(sidecar, activeSave);
            _activeSessionSidecar = sidecar;
            sidecar.Save(activeSave);
            ModLog.Flow("Sidecar", "01", "写回 " + activeSave + ".json " + sidecar.Describe());
            ModLog.Flow("ContinuePrep", "04", "完成 path='" + activeSave + "' engine='" + sidecar.WorldEngine + "' seed=" + sidecar.QolSeed);
        }

        /// <summary>为指定已落盘单机文件（如 1.1.0 SaveGame 生成的 Guid.sv）持久化伴生元数据与中层层深修正。</summary>
        internal void PersistSingleplayerSaveSidecar(string targetSavePath)
        {
            if (ShouldUseMpSave()) return;
            var ctx = SnapshotGameContext();
            PersistCurrentSaveForContinue(ref ctx, null, null, targetSavePath);
        }

        private void RestoreSingleplayerSlot(
            string slotFullPath,
            SlotSidecar sidecar,
            bool backupBefore,
            bool stageOnlyForImmediateLoad,
            out string stagedSavePath)
        {
            string targetPath = stageOnlyForImmediateLoad ? PendingLoadSavePath : GameSavePath;
            if (!stageOnlyForImmediateLoad && backupBefore)
            {
                bool backedUp = false;
                if (File.Exists(targetPath))
                {
                    BackupStandaloneSingleplayerFile(targetPath);
                    backedUp = true;
                }
                if (backedUp) PruneBeforeLoadBackups();
            }
            else if (stageOnlyForImmediateLoad)
            {
                string parentDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);
            }

            CopyFileAtomic(slotFullPath, targetPath);
            if (!stageOnlyForImmediateLoad)
            {
                // 刷新时间戳确保在游戏 1.1.0 原生 Saved Runs 列表中排在最前。
                try { File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow); } catch { }
                QolBridge.ResetCurrentSaveFileToVanilla();
            }

            if (!IsEmptySidecar(sidecar) && !QolBridge.IsQolPresent() && sidecar.HasPlayerPos)
            {
                NormalizeSaveBiome(targetPath, sidecar.Biome);
            }
            InvalidateRunIdCache();
#if DEBUG
            TryParseSvHeader(targetPath, out ParsedSvHeader restoredHeader);
            ModLog.Flow("SwitchSlot", "04", Path.GetFileName(targetPath) + " 已写入 cId=" + restoredHeader.RunId
                + " character=" + (restoredHeader.Character?.ToString(CultureInfo.InvariantCulture) ?? "?"));
#endif

            sidecar.Save(targetPath);
            ModLog.Flow("Sidecar", "01", "写回 " + targetPath + ".json " + sidecar.Describe());
            if (stageOnlyForImmediateLoad)
            {
                // 仅立即回档（切场景前）当场武装世界引擎与坐标上下文；主菜单仅恢复 save.sv 落盘，待实际点击 LoadRun 时由 ContinueGameLoadPatch 按目标文件武装，避免改点 New Run / 其他槽位时残留跨路径状态。
                PrepareWorldForSlot(sidecar, targetPath);
                RecordActiveSingleplayerSlot(slotFullPath, sidecar);
                // 1.1.0 SaveSystem.TryLoadGame 必须凭非空 runToLoad 加载并自动删除该暂存文件，切勿直接指向 slots/ 原件。
                SaveSystem.runToLoad = targetPath;
            }
            stagedSavePath = targetPath;
            ModLog.Flow("SwitchSlot", "05", "槽位恢复完成 staged=" + stagedSavePath + " armed=" + stageOnlyForImmediateLoad + " sidecar=" + sidecar.Describe());
        }
    }
}
