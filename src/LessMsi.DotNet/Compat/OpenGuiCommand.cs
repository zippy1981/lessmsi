using System.Collections.Generic;
using NDesk.Options;

namespace LessMsi.Cli
{
    /// <summary>The GUI is a .NET Framework Windows Forms program, so this build has none.</summary>
    internal class OpenGuiCommand : LessMsiCommand
    {
        public override void Run(List<string> args)
        {
            throw new OptionException("This build of lessmsi has no GUI.", "o");
        }

        public static void ShowGui(List<string> args)
        {
            ShowHelpCommand.ShowHelp("");
        }
    }
}
