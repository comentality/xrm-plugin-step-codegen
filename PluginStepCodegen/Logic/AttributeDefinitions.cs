using System.IO;
using System.Reflection;

namespace PluginStepCodegen.Logic
{
    /// <summary>
    /// The dependency-free subset of XrmTools.Meta.Attributes that this tool can drop
    /// into a project, so emitted attributes compile without the NuGet package or the
    /// Xrm Tools Visual Studio extension.
    /// </summary>
    public static class AttributeDefinitions
    {
        public const string FileName = "XrmToolsMetaAttributes.cs";

        private const string ResourceName = "PluginStepCodegen.XrmToolsMetaAttributes.cs";

        public static string Source
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream(ResourceName))
                {
                    if (stream == null)
                    {
                        throw new FileNotFoundException("Embedded resource '" + ResourceName + "' is missing.");
                    }

                    using (var reader = new StreamReader(stream))
                    {
                        return reader.ReadToEnd();
                    }
                }
            }
        }

        public enum FileState
        {
            Missing,
            Current,
            Different
        }

        /// <summary>
        /// Whether the file at <paramref name="path"/> is absent, already says what
        /// <see cref="Source"/> says, or says something else. Line endings and a byte order
        /// mark do not count as different: git rewrites both on checkout, and rewriting the
        /// file over them would only leave a change for somebody to wonder about.
        /// </summary>
        public static FileState StateOf(string path)
        {
            if (!File.Exists(path))
            {
                return FileState.Missing;
            }

            return string.Equals(Normalize(File.ReadAllText(path)), Normalize(Source), System.StringComparison.Ordinal)
                ? FileState.Current
                : FileState.Different;
        }

        private static string Normalize(string text)
        {
            return text.Replace("\r\n", "\n").TrimStart('﻿');
        }
    }
}
