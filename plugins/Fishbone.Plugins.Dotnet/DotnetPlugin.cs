// --------------------------------------------------------------------------------
// DotnetPlugin.cs
//
// puts every public type of the .net runtime into a script under its full
// name, like System.IO.File or System.Net.Sockets.TcpClient.
// --------------------------------------------------------------------------------

using System.Reflection;

namespace Fishbone.Plugins.Dotnet;

public sealed class DotnetPlugin : IFishbonePlugin
{
    public void Register(FishboneConfiguration config)
    {
        // the runtime's own dlls, not the host's or other plugins'
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string[] files = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

        foreach (string file in files.Where(file => Path.GetDirectoryName(file) == runtime))
        {
            Type[] types;
            try
            {
                types = Assembly.Load(Path.GetFileNameWithoutExtension(file)).GetExportedTypes();
            }
            catch (Exception exception) when (exception is BadImageFormatException or FileLoadException or FileNotFoundException)
            {
                continue; // a native dll next to the managed ones
            }

            // scripts have no syntax for generic arguments, and nested types aren't reachable by name
            foreach (Type type in types.Where(type => !type.IsGenericTypeDefinition && !type.IsNested && type.Namespace is not null))
            {
                try
                {
                    config.AddType(type, type.FullName);
                }
                catch (ArgumentException)
                {
                    // a part of the name a script can't write, like a keyword
                }
            }
        }
    }
}
