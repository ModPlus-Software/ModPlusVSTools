using System;
using System.IO;

using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

using ModPlusVSTools.Localization;

namespace ModPlusVSTools.Services
{
    /// <summary>
    /// Отслеживает сборку проектов средствами Visual Studio и после сборки конфигурации Debug
    /// помещает в буфер обмена полный путь к собранной сборке (ключевому выходу проекта).
    /// </summary>
    /// <remarks>
    /// Если в одной операции собиралось несколько проектов (например, зависимости), копируется путь
    /// проекта, собранного последним: по порядку сборки это проект, зависящий от остальных.
    /// Сборки командами ModPlus → «Собрать» сюда не попадают — они выполняются внешним MSBuild.
    /// </remarks>
    internal sealed class BuildOutputClipboardService : IVsUpdateSolutionEvents2, IDisposable
    {
        private const string DebugConfigurationName = "Debug";

        private readonly ModPlusVSToolsPackage _package;
        private IVsSolutionBuildManager2? _buildManager;
        private uint _cookie;
        private string? _lastOutputPath;

        private BuildOutputClipboardService(ModPlusVSToolsPackage package)
        {
            _package = package;
        }

        /// <summary>
        /// Создаёт сервис и подписывает его на события сборки решения.
        /// </summary>
        public static BuildOutputClipboardService? Create(ModPlusVSToolsPackage package)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (Package.GetGlobalService(typeof(SVsSolutionBuildManager)) is not IVsSolutionBuildManager2 buildManager)
            {
                System.Diagnostics.Debug.WriteLine("ModPlusVSTools: не удалось получить SVsSolutionBuildManager");
                return null;
            }

            var service = new BuildOutputClipboardService(package);
            if (ErrorHandler.Failed(buildManager.AdviseUpdateSolutionEvents(service, out var cookie)))
                return null;

            service._buildManager = buildManager;
            service._cookie = cookie;
            return service;
        }

        private bool IsEnabled => _package.OptionsPage.CopyDebugOutputPathToClipboard;

        /// <inheritdoc/>
        public int UpdateSolution_Begin(ref int pfCancelUpdate)
        {
            _lastOutputPath = null;
            return VSConstants.S_OK;
        }

        /// <inheritdoc/>
        public int UpdateSolution_Done(int fSucceeded, int fModified, int fCancelCommand)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var path = _lastOutputPath;
            _lastOutputPath = null;

            if (!IsEnabled || fCancelCommand != 0 || string.IsNullOrEmpty(path))
                return VSConstants.S_OK;

            try
            {
                Ui.SetClipboardText(path!);
                SetStatusBar("ModPlus: путь к сборке скопирован в буфер обмена — " + path);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine("ModPlusVSTools: не удалось скопировать путь к сборке: " + exception);
            }

            return VSConstants.S_OK;
        }

        /// <inheritdoc/>
        public int UpdateSolution_StartUpdate(ref int pfCancelUpdate) => VSConstants.S_OK;

        /// <inheritdoc/>
        public int UpdateSolution_Cancel()
        {
            _lastOutputPath = null;
            return VSConstants.S_OK;
        }

        /// <inheritdoc/>
        public int OnActiveProjectCfgChange(IVsHierarchy pIVsHierarchy) => VSConstants.S_OK;

        /// <inheritdoc/>
        public int UpdateProjectCfg_Begin(IVsHierarchy pHierProj, IVsCfg pCfgProj, IVsCfg pCfgSln, uint dwAction, ref int pfCancel)
            => VSConstants.S_OK;

        /// <inheritdoc/>
        public int UpdateProjectCfg_Done(IVsHierarchy pHierProj, IVsCfg pCfgProj, IVsCfg pCfgSln, uint dwAction, int fSuccess, int fCancel)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (!IsEnabled || fSuccess == 0 || fCancel != 0 || pCfgProj == null)
                return VSConstants.S_OK;

            // Только сборка/пересборка (не очистка, не развёртывание)
            if ((dwAction & (uint)VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_BUILD) == 0)
                return VSConstants.S_OK;

            try
            {
                if (ErrorHandler.Failed(pCfgProj.get_DisplayName(out var displayName)) ||
                    !IsDebugConfiguration(displayName))
                {
                    return VSConstants.S_OK;
                }

                var path = GetKeyOutputPath(pCfgProj) ?? GetTargetPathProperty(pHierProj, displayName);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    _lastOutputPath = path;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine("ModPlusVSTools: не удалось получить путь к сборке проекта: " + exception);
            }

            return VSConstants.S_OK;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (_buildManager != null && _cookie != 0)
            {
                _buildManager.UnadviseUpdateSolutionEvents(_cookie);
                _cookie = 0;
                _buildManager = null;
            }
        }

        /// <summary>
        /// Имя конфигурации проекта имеет вид «Debug|x64» — сравнивается часть до «|».
        /// </summary>
        private static bool IsDebugConfiguration(string? displayName)
        {
            if (string.IsNullOrEmpty(displayName))
                return false;

            var separatorIndex = displayName!.IndexOf('|');
            var configurationName = separatorIndex >= 0 ? displayName.Substring(0, separatorIndex) : displayName;
            return string.Equals(configurationName.Trim(), DebugConfigurationName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Путь к ключевому выходу проекта из группы выходов «Built» (работает и для классических, и для SDK-проектов).
        /// </summary>
        private static string? GetKeyOutputPath(IVsCfg projectCfg)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (projectCfg is not IVsProjectCfg2 projectCfg2 ||
                ErrorHandler.Failed(projectCfg2.OpenOutputGroup("Built", out var outputGroup)) ||
                outputGroup == null)
            {
                return null;
            }

            if (outputGroup is IVsOutputGroup2 outputGroup2 &&
                ErrorHandler.Succeeded(outputGroup2.get_KeyOutputObject(out var keyOutput)) &&
                keyOutput != null)
            {
                if (ErrorHandler.Succeeded(keyOutput.get_DeploySourceURL(out var url)) && TryGetLocalPath(url, out var fromUrl))
                    return fromUrl;

                if (ErrorHandler.Succeeded(keyOutput.get_CanonicalName(out var canonicalName)) && IsRootedPath(canonicalName))
                    return canonicalName;
            }

            if (ErrorHandler.Succeeded(outputGroup.get_KeyOutput(out var keyOutputName)) && IsRootedPath(keyOutputName))
                return keyOutputName;

            return null;
        }

        /// <summary>
        /// Запасной вариант: вычисленное свойство MSBuild TargetPath для конфигурации проекта.
        /// </summary>
        private static string? GetTargetPathProperty(IVsHierarchy? hierarchy, string configurationName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (hierarchy is not IVsBuildPropertyStorage storage)
                return null;

            return ErrorHandler.Succeeded(storage.GetPropertyValue(
                       "TargetPath",
                       configurationName,
                       (uint)_PersistStorageType.PST_PROJECT_FILE,
                       out var value)) &&
                   IsRootedPath(value)
                ? value
                : null;
        }

        private static bool TryGetLocalPath(string? url, out string path)
        {
            path = string.Empty;
            if (string.IsNullOrEmpty(url))
                return false;

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                path = uri.LocalPath;
                return true;
            }

            if (IsRootedPath(url))
            {
                path = url!;
                return true;
            }

            return false;
        }

        private static bool IsRootedPath(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return false;

            try
            {
                return Path.IsPathRooted(path);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static void SetStatusBar(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
                statusBar.SetText(text);
        }
    }
}
