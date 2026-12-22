using System;
using System.ComponentModel.Design;

using Microsoft.VisualStudio.Shell;

using Task = System.Threading.Tasks.Task;

namespace ModPlusVSTools.Commands
{
    /// <summary>
    /// Переключаемая команда «Расширения → ModPlus → Копировать путь к dll после сборки Debug».
    /// Состояние хранится в настройках расширения (<see cref="ModPlusVSToolsOptionsPage.CopyDebugOutputPathToClipboard"/>).
    /// </summary>
    internal sealed class CopyDebugOutputPathCommand
    {
        /// <summary>Идентификатор команды. Должен совпадать с CopyDebugOutputPathCommandId в vsct.</summary>
        public const int CommandId = 0x0106;

        /// <summary>GUID набора команд. Должен совпадать с guidModPlusVSToolsCmdSet в vsct.</summary>
        public static readonly Guid CommandSet = new Guid("7fd404e2-acb2-429b-987e-656d85da941c");

        /// <summary>
        /// Регистрирует команду.
        /// </summary>
        public static async Task InitializeAsync(ModPlusVSToolsPackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            if (await package.GetServiceAsync(typeof(IMenuCommandService)) is not OleMenuCommandService commandService)
                return;

            var command = new OleMenuCommand(
                (_, _) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();

                    var options = package.OptionsPage;
                    options.CopyDebugOutputPathToClipboard = !options.CopyDebugOutputPathToClipboard;
                    options.SaveSettingsToStorage();
                },
                new CommandID(CommandSet, CommandId));

            command.BeforeQueryStatus += (sender, _) =>
            {
                if (sender is OleMenuCommand menuCommand)
                    menuCommand.Checked = package.OptionsPage.CopyDebugOutputPathToClipboard;
            };

            commandService.AddCommand(command);
        }
    }
}
