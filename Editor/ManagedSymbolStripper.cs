using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace LightSide.Lean
{
    /// <summary>
    /// Removes the <c>.pdb</c> files beside the managed assemblies of a Mono release player while
    /// <see cref="LeanSettings.StripManagedSymbols"/> is on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Above Disabled stripping, UnityLinker writes a portable <c>.pdb</c> for every assembly it links and Unity ships it in
    /// the player's <c>Managed</c> folder. A release player reads them only for the file names and line numbers of managed
    /// stack traces; a development build keeps them for the script debugger.
    /// </para>
    /// <para>
    /// Gradle packages an Android player, so the files leave every module of the generated Gradle project before it runs,
    /// which also keeps them out of an exported project. A Windows or Linux player is complete when its build ends, and
    /// they leave its folder then. A macOS player keeps them: Unity signs the app bundle while it builds it, and removing
    /// a sealed file afterwards breaks that signature.
    /// </para>
    /// </remarks>
    internal sealed class ManagedSymbolStripper : IPreprocessBuildWithReport, IPostGenerateGradleAndroidProject,
        IPostprocessBuildWithReport
    {
        private const string Extension = ".pdb";
        private const string ManagedDirectory = "Managed";
        private const string GradleManagedDirectory = "src/main/assets/bin/Data/" + ManagedDirectory;

        private static bool active;

        /// <inheritdoc/>
        public int callbackOrder => 0;

        /// <inheritdoc/>
        public void OnPreprocessBuild(BuildReport report)
        {
            var summary = report.summary;
            active = LeanSettings.StripManagedSymbols && (summary.options & BuildOptions.Development) == 0 &&
                     PlayerSettings.GetScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(summary.platformGroup)) ==
                     ScriptingImplementation.Mono2x;
        }

        /// <inheritdoc/>
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            if (!active) return;
            Remove(Directory.GetDirectories(Path.GetDirectoryName(path))
                .Select(module => Path.Combine(module, GradleManagedDirectory))
                .Where(Directory.Exists)
                .SelectMany(directory => Directory.GetFiles(directory, "*" + Extension)));
        }

        /// <inheritdoc/>
        public void OnPostprocessBuild(BuildReport report)
        {
            if (!active) return;
            switch (report.summary.platform)
            {
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneLinux64:
                    Remove(report.GetFiles().Select(file => file.path).Where(IsManagedSymbols));
                    break;
                case BuildTarget.StandaloneOSX:
                    Debug.Log("[Lean] macOS players keep their managed .pdb files: Unity signs the app bundle while " +
                              "it builds it, and removing a file afterwards breaks the signature.");
                    break;
            }
        }

        private static bool IsManagedSymbols(string path) =>
            path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), ManagedDirectory, StringComparison.OrdinalIgnoreCase);

        private static void Remove(IEnumerable<string> files)
        {
            var count = 0;
            var bytes = 0L;
            foreach (var file in files)
            {
                bytes += new FileInfo(file).Length;
                File.Delete(file);
                count++;
            }

            Debug.Log(count == 0
                ? "[Lean] This player has no managed .pdb files to remove."
                : $"[Lean] Removed {count} managed .pdb files from this player: {bytes / 1048576f:F2} MiB.");
        }
    }
}
