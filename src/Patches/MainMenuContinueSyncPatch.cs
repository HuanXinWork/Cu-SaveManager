using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace CasualtiesUnknown.SaveManager
{
    /// <summary>适配游戏 1.1.0 原生多存档列表与 QoL 1.1.8 MainMenuSavePanel：恢复槽位后重建原版 saveMenu 并触发 QoL 按钮自刷新。</summary>
    internal static class MainMenuContinueSyncPatch
    {
        private const string QolPanelTypeName = "QoL_Unknown.MainMenuSavePanel";

        private static readonly FieldInfo PreRunBlankTextField =
            typeof(PreRunScript).GetField("blankText", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static bool _qolResolved;
        private static Type _qolPanelType;
        private static FieldInfo _qolPanelObjField;
        private static MethodInfo _qolRefreshContinueMethod;

        internal static void ResetPatchState()
        {
            _qolResolved = false;
            _qolPanelType = null;
            _qolPanelObjField = null;
            _qolRefreshContinueMethod = null;
        }

        /// <summary>解析 QoL 1.1.8 MainMenuSavePanel.RefreshContinueButton 反射句柄；不再劫持 Show() 或覆盖 ContinueVanilla 文案与可用态。</summary>
        internal static void TryInstallQolPatch(Harmony harmony)
        {
            ResolveQolPanelMembers();
        }

        /// <summary>主菜单恢复槽位后调用：保持 1.1.0 loadButton 可用，清空并重建原版 saveMenu 列表，并同步刷新 QoL 1.1.8 ContinueVanilla 状态。</summary>
        internal static void RefreshMainMenuContinueState()
        {
            try
            {
                PreRunScript preRun = PreRunScript.instance;
                if (preRun == null) return;

                // 1.1.0 中 loadButton 固定作为原版多存档菜单 / QoL 面板入口，不得用仅检查 SaveSystem.runToLoad 的 HasSave() 将其置灰。
                if (preRun.loadButton != null)
                {
                    preRun.loadButton.interactable = true;
                }

                RebuildVanillaSaveMenuList(preRun);
                TryRefreshQolContinueButton();
            }
            catch (Exception ex)
            {
                ModLog.Debug($"[MainMenuContinueSync] 刷新主菜单多存档列表失败：{ex.Message}");
            }
        }

        private static void RebuildVanillaSaveMenuList(PreRunScript preRun)
        {
            if (preRun == null) return;

            // 原版 PreRunScript.RefreshSaves() 假设仅在 Start() 执行一次，不会清空 saveContent 旧条目也不复位 blankText。
            RectTransform content = preRun.saveContent;
            if (content != null)
            {
                for (int i = content.childCount - 1; i >= 0; i--)
                {
                    Transform child = content.GetChild(i);
                    if (child == null) continue;
                    child.SetParent(null, worldPositionStays: false);
                    UnityEngine.Object.Destroy(child.gameObject);
                }
            }

            // 项目未直接引用 Unity.TextMeshPro，经反射取 blankText 并按 Behaviour 复位 enabled 保持零额外编译依赖。
            if (PreRunBlankTextField?.GetValue(preRun) is Behaviour blankBehaviour)
            {
                blankBehaviour.enabled = false;
            }

            preRun.RefreshSaves();
        }

        private static void TryRefreshQolContinueButton()
        {
            try
            {
                ResolveQolPanelMembers();
                if (_qolPanelObjField == null || _qolRefreshContinueMethod == null) return;

                GameObject panelObj = _qolPanelObjField.GetValue(null) as GameObject;
                if (panelObj == null) return;

                _qolRefreshContinueMethod.Invoke(null, null);
            }
            catch (Exception ex)
            {
                ModLog.Debug($"[MainMenuContinueSync] 触发 QoL MainMenuSavePanel.RefreshContinueButton 失败：{ex.Message}");
            }
        }

        private static void ResolveQolPanelMembers()
        {
            if (_qolPanelType != null) return;
            if (_qolResolved && Interop.InteropBootstrap.PluginScanComplete) return;

            _qolResolved = true;
            try
            {
                Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    Assembly asm = assemblies[i];
                    if (asm == null) continue;
                    Type found = asm.GetType(QolPanelTypeName, throwOnError: false);
                    if (found != null)
                    {
                        _qolPanelType = found;
                        _qolPanelObjField = found.GetField("panelObj", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                        _qolRefreshContinueMethod = found.GetMethod(
                            "RefreshContinueButton",
                            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                            binder: null,
                            types: Type.EmptyTypes,
                            modifiers: null);
                        ModLog.Debug("[MainMenuContinueSync] 已解析 QoL MainMenuSavePanel 刷新句柄 refresh="
                            + (_qolRefreshContinueMethod != null ? "ok" : "missing"));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLog.Debug($"[MainMenuContinueSync] 查找 {QolPanelTypeName} 失败：{ex.Message}");
            }
        }
    }
}
