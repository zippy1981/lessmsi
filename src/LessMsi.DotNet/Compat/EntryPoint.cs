namespace LessMsi.Cli
{
    /// <summary>
    /// The shared Program.Main is marked [STAThread] for the GUI's sake, and Nano Server can't start
    /// a single-threaded apartment. An attribute only counts on the entry point, so enter here.
    /// </summary>
    internal static class EntryPoint
    {
        private static int Main(string[] args) => Program.Main(args);
    }
}
