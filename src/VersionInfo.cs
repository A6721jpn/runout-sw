using System.Reflection;

[assembly: AssemblyVersion(RunoutSw.AddinIdentity.Version)]
[assembly: AssemblyFileVersion(RunoutSw.AddinIdentity.Version)]

namespace RunoutSw
{
    internal static class AddinIdentity
    {
        internal const string Version = "0.4.0.1";
        internal const string AssemblyName = "RunoutSw." + Version;
        internal const string Guid = "B1E5E93C-D630-4C4C-A12A-7A23EBF5924E";
        internal const string ProgId = "RunoutSw.Addin." + Version;
        internal const string Title = "Runout SW " + Version;
        internal const int CommandGroup = 42152;
    }
}
