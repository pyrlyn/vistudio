using System;
using System.IO;
using System.Reflection;

namespace Vistudio.TestAdapter
{
    /// <summary>
    /// The test host (Common7\IDE\CommonExtensions\Microsoft\TestWindow\VsTest\TestHostNetFramework) has no
    /// Newtonsoft.Json, which Vistudio.Core uses for the Dart JSON reporter, CTest listings and Cargo artifacts. It is
    /// loaded from the Visual Studio installation the host belongs to (Common7\IDE\PrivateAssemblies) instead of
    /// shipping a second copy in the VSIX.
    /// </summary>
    internal static class HostAssemblies
    {
        private static int registered;

        internal static void Register()
        {
            if (System.Threading.Interlocked.Exchange(ref registered, 1) != 0) return;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        }

        private static Assembly? Resolve(object? sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name);
            if (!string.Equals(name.Name, "Newtonsoft.Json", StringComparison.OrdinalIgnoreCase)) return null;
            for (var folder = AppDomain.CurrentDomain.BaseDirectory; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder.TrimEnd('\\')))
            {
                if (!string.Equals(Path.GetFileName(folder.TrimEnd('\\')), "IDE", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var sub in new[] { "PrivateAssemblies", "PublicAssemblies" })
                {
                    var candidate = Path.Combine(folder, sub, "Newtonsoft.Json.dll");
                    if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                }
            }
            return null;
        }
    }
}
