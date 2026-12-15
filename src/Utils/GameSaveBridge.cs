using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CasualtiesUnknown.SaveManager.Interop;
using HarmonyLib;
using UnityEngine;

namespace CasualtiesUnknown.SaveManager
{
    /// <summary>封装单机 SaveSystem.SaveGame 调用、1.1.0 随机 Guid 落盘捕获、临时快照清理与进层过渡态判据。</summary>
    internal static class GameSaveBridge
    {
        private static readonly FieldInfo DoingRegenField = AccessTools.Field(typeof(WorldGeneration), "doingRegen");

        /// <summary>标识本次 SaveSystem.SaveGame 仅用于本模组槽位/自动备份临时快照，禁止在 persistentDataPath 写伴生 sidecar 或长期保留。</summary>
        internal static bool IsInternalSnapshotSave { get; private set; }

        /// <summary>最近一次单机 SaveSystem.SaveGame 实际写出的 .sv 路径（含临时快照，供紧随其后的槽位复制读取）。</summary>
        internal static string LastWrittenSingleplayerSavePath { get; private set; }

        /// <summary>当前冒险会话内由用户/保存退出触发的持久单机落盘路径；新局与退回主菜单后清空，防止误改无关历史存档。</summary>
        internal static string LastWrittenInCurrentRun { get; private set; }

        internal static void RecordSingleplayerSaveWritten(string path, bool persistentUserSave)
        {
            LastWrittenSingleplayerSavePath = path;
            if (persistentUserSave && !string.IsNullOrEmpty(path))
            {
                LastWrittenInCurrentRun = path;
            }
        }

        internal static void ClearSessionWrittenSave()
        {
            LastWrittenSingleplayerSavePath = null;
            LastWrittenInCurrentRun = null;
        }

        /// <summary>在 SaveSystem.SaveGame 执行前抓拍 persistentDataPath 下既有 .sv 的路径与写盘时间戳，严格区分本次新增/改写。</summary>
        internal static Dictionary<string, long> SnapshotRootSvFiles()
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string root = Application.persistentDataPath;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return map;
                string[] files = Directory.GetFiles(root, "*.sv");
                for (int i = 0; i < files.Length; i++)
                {
                    string full = Path.GetFullPath(files[i]);
                    map[full] = File.GetLastWriteTimeUtc(full).Ticks;
                }
            }
            catch { }
            return map;
        }

        /// <summary>严格按「本次新增 .sv 差集 → 时间戳严格更新项 → 经差集校验的 QoL LastWrittenSavePath」定位本次 SaveGame 写出的单机文件，绝不误命中调用前已存在的未变动存档。</summary>
        internal static string ResolveNewlyWrittenSv(Dictionary<string, long> beforeFiles, DateTime notBeforeUtc)
        {
            try
            {
                string root = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(root) && Directory.Exists(root))
                {
                    string bestAdded = null;
                    long bestAddedTicks = long.MinValue;
                    string bestUpdated = null;
                    long bestUpdatedTicks = long.MinValue;

                    string[] files = Directory.GetFiles(root, "*.sv");
                    for (int i = 0; i < files.Length; i++)
                    {
                        string full = Path.GetFullPath(files[i]);
                        long ticks = File.GetLastWriteTimeUtc(full).Ticks;
                        if (beforeFiles == null)
                        {
                            if (MpSaveLocator.IsGuidSingleplayerSaveFile(full) && ticks >= notBeforeUtc.Ticks && ticks >= bestAddedTicks)
                            {
                                bestAdded = full;
                                bestAddedTicks = ticks;
                            }
                            continue;
                        }

                        if (!beforeFiles.TryGetValue(full, out long prevTicks))
                        {
                            if (bestAdded == null || ticks >= bestAddedTicks)
                            {
                                bestAdded = full;
                                bestAddedTicks = ticks;
                            }
                        }
                        else if (ticks > prevTicks && (bestUpdated == null || ticks >= bestUpdatedTicks))
                        {
                            bestUpdated = full;
                            bestUpdatedTicks = ticks;
                        }
                    }

                    if (!string.IsNullOrEmpty(bestAdded)) return bestAdded;
                    if (!string.IsNullOrEmpty(bestUpdated)) return bestUpdated;

                    string qolLast = QolBridge.GetLastWrittenSavePath();
                    if (!string.IsNullOrEmpty(qolLast))
                    {
                        string fullQol = Path.GetFullPath(qolLast);
                        if (beforeFiles == null
                            || !beforeFiles.TryGetValue(fullQol, out long prevTicks)
                            || File.GetLastWriteTimeUtc(fullQol).Ticks > prevTicks)
                        {
                            return fullQol;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        /// <summary>删除本模组内部快照生成的临时 Guid.sv（及其残留 sidecar），避免自动备份/手动建槽塞满原版 1.1.0 存档列表。</summary>
        internal static void DeleteEphemeralSnapshot(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                // 仅允许清理 persistentDataPath 根目录下的随机 Guid 命名快照，绝不误删玩家 save.sv 或 QoL 槽位。
                if (!MpSaveLocator.IsGuidSingleplayerSaveFile(path)) return;
                string root = Application.persistentDataPath;
                if (string.IsNullOrEmpty(root)) return;
                string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string dir = Path.GetDirectoryName(Path.GetFullPath(path))?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(dir, fullRoot, StringComparison.OrdinalIgnoreCase)) return;

                if (File.Exists(path)) File.Delete(path);
                SlotSidecar.DeleteFor(path);
                if (string.Equals(LastWrittenSingleplayerSavePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    LastWrittenSingleplayerSavePath = null;
                }
            }
            catch (Exception ex)
            {
                ModLog.Debug($"清理临时单机快照失败（{path}）：{ex.Message}");
            }
        }

        /// <summary>在玩家相机、身体与世界实例齐全时调用 SaveSystem.SaveGame，成功返回 true。</summary>
        internal static bool TrySaveGame() => TrySaveGame(ephemeralSnapshot: false, out _);

        /// <summary>调用 SaveSystem.SaveGame 并返回单机模式实际落盘路径；ephemeralSnapshot=true 时跳过根目录 sidecar 持久化。</summary>
        internal static bool TrySaveGame(bool ephemeralSnapshot, out string writtenPath)
        {
            writtenPath = null;
            bool prevFlag = IsInternalSnapshotSave;
            bool isSingleplayer = !MultiplayerBridge.IsMultiplayerRunning();
            Dictionary<string, long> beforeFiles = isSingleplayer ? SnapshotRootSvFiles() : null;
            DateTime notBeforeUtc = DateTime.UtcNow.AddSeconds(-2.0);
            try
            {
                if (PlayerCamera.main == null || PlayerCamera.main.body == null || WorldGeneration.world == null)
                    return false;

                IsInternalSnapshotSave = ephemeralSnapshot;
                if (isSingleplayer) LastWrittenSingleplayerSavePath = null;
                SaveSystem.SaveGame();

                if (isSingleplayer)
                {
                    writtenPath = !string.IsNullOrEmpty(LastWrittenSingleplayerSavePath)
                        && File.Exists(LastWrittenSingleplayerSavePath)
                        && (beforeFiles == null || !beforeFiles.TryGetValue(Path.GetFullPath(LastWrittenSingleplayerSavePath), out long prev)
                            || File.GetLastWriteTimeUtc(LastWrittenSingleplayerSavePath).Ticks > prev)
                        ? LastWrittenSingleplayerSavePath
                        : ResolveNewlyWrittenSv(beforeFiles, notBeforeUtc);
                    LastWrittenSingleplayerSavePath = writtenPath;
                    if (string.IsNullOrEmpty(writtenPath) || !File.Exists(writtenPath))
                    {
                        ModLog.Warning("SaveSystem.SaveGame() 执行完毕，但未在 persistentDataPath 中找到新写出的单机存档文件");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                if (isSingleplayer && ephemeralSnapshot && beforeFiles != null)
                {
                    // 若原版已写出临时 Guid.sv 但外部 Postfix 抛错，按差集兜底清理该临时文件避免泄漏。
                    string orphan = ResolveNewlyWrittenSv(beforeFiles, notBeforeUtc);
                    if (!string.IsNullOrEmpty(orphan) && !beforeFiles.ContainsKey(Path.GetFullPath(orphan)))
                    {
                        DeleteEphemeralSnapshot(orphan);
                    }
                }
                ModLog.Warning($"调用游戏 SaveGame() 失败：{ex.Message}");
                return false;
            }
            finally
            {
                IsInternalSnapshotSave = prevFlag;
            }
        }

        /// <summary>世界是否正处于生成、未就绪或进下一层（doingRegen）过渡中。</summary>
        internal static bool IsWorldRegenerating()
        {
            try
            {
                var world = WorldGeneration.world;
                if (world == null) return false;
                if (world.generatingWorld || !world.worldExists) return true;
                if (DoingRegenField == null)
                {
                    InteropDiagnostics.WarnOnce("WorldGeneration.doingRegen",
                        "WorldGeneration.doingRegen not found; layer transition check degraded.");
                    return false;
                }
                if (DoingRegenField.GetValue(world) is bool doing && doing) return true;
            }
            catch { }
            return false;
        }

        internal static bool CanSnapshotCurrentLayer()
            => WorldGeneration.world != null && !IsWorldRegenerating();
    }
}
