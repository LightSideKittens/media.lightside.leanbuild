using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace LightSide.Lean
{
    /// <summary>
    /// Lays the project's patches over their packages: <see cref="PatchStore.Permanent"/>'s for good, and
    /// <see cref="PatchStore.Build"/>'s and <see cref="UIToolkitDefines"/>'s rewrites for the length of one build.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The window for a build patch is <see cref="OnPreprocessBuild"/>: the editor's own assemblies are
    /// already compiled and the player's are not, so a source edit made here reaches the player and
    /// nothing else. Measured on 6000.6 — a file rewritten in a package cache during preprocess appears in
    /// the player assembly, is absent from the editor assembly, and provokes no domain reload.
    /// </para>
    /// <para>
    /// This is why patches beat vendoring a package: the archive is small, it lives in the project, and
    /// a machine that re-downloads its packages on every run gets the patch applied again on every run.
    /// </para>
    /// <para>
    /// A build that fails never reaches <see cref="OnPostprocessBuild"/>, and patched files left inside a
    /// package are what the editor then compiles — a confusing state that reads as if the developer's own
    /// edits broke the project. So the undo is reached three ways: the postprocess callback, a delayed
    /// call scheduled the moment the patches go on, which runs on the first editor tick after the build
    /// returns whichever way it went, and the next editor load, from a record written to disk before
    /// anything is touched.
    /// </para>
    /// <para>
    /// The two stores meet in one place on purpose. An undo puts back what a build patch found, which for
    /// a package that a permanent patch also covers is the permanently patched file — so the undo has to
    /// run before the permanent pass, and the permanent pass before the build patches that may overwrite
    /// the same files. Split across callbacks whose order Unity does not define, that sequence would be a
    /// race.
    /// </para>
    /// </remarks>
    internal sealed class PatchApplier : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        private const string PendingFile = LeanPaths.Work + "/pending-restore.txt";
        private const string BackupDirectory = LeanPaths.Work + "/backup";

        /// <summary>Runs before anything that reads the player's code, so the patched source is what it sees.</summary>
        public int callbackOrder => -1000;

        /// <inheritdoc/>
        public void OnPreprocessBuild(BuildReport report)
        {
            try
            {
                Prepare();
            }
            catch (Exception failure) when (failure is not BuildFailedException)
            {
                throw new BuildFailedException(failure);
            }
        }

        private static void Prepare()
        {
            Restore();
            PermanentPatches.Apply(out var failed);
            if (failed != null) throw failed;
            EditorApplication.delayCall += Restore;

            var applied = 0;
            foreach (var stored in PatchStore.Build.Read())
            {
                var name = Path.GetFileName(stored.Path);
                if (!stored.Usable)
                {
                    Debug.LogWarning($"[Lean] Skipped patch '{name}': {stored.Problem}");
                    continue;
                }
                if (stored.Concern != null)
                    Debug.LogWarning($"[Lean] Patch '{name}': {stored.Concern}");

                stored.Patch.Apply(stored.Target, Preserve);

                applied++;
                Debug.Log($"[Lean] Patched {stored.Patch.Package}@{stored.Target.version} for this build: " +
                          string.Join(", ", stored.Patch.Entries));
            }

            if (applied > 0) Debug.Log($"[Lean] {applied} patch(es) applied for this build.");

            if (LeanSettings.StripUIToolkit) UIToolkitDefines.Remove(Preserve);
        }

        /// <inheritdoc/>
        public void OnPostprocessBuild(BuildReport report) => Restore();

        private static void Preserve(PackageInfo package, string relative, string live)
        {
            var line = $"{(live == null ? 'A' : 'R')}\t{package.name}\t{relative}\t{package.version}\t{package.resolvedPath}";
            if (line.Contains('\n') || line.Contains('\r') || line.Count(c => c == '\t') != 4)
                throw new InvalidDataException("[Lean] Cannot record a path containing a tab or line break.");
            var saved = Path.Combine(BackupDirectory, package.name, relative);
            if (live != null && !File.Exists(saved))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                File.Copy(live, saved);
            }
            Directory.CreateDirectory(LeanPaths.Work);
            File.AppendAllText(PendingFile, line + "\n");
        }

        /// <summary>Puts every file a build patch replaced back the way the package had it.</summary>
        [MenuItem("Tools/LightSide/Lean/Undo this build's patches")]
        internal static void Restore()
        {
            LeanPaths.Adopt();
            if (!File.Exists(PendingFile))
            {
                if (Directory.Exists(BackupDirectory)) throw Pending("There are backups without a journal.");
                return;
            }

            var packages = PackageInfo.GetAllRegisteredPackages().ToDictionary(package => package.name);
            var lines = File.ReadAllText(PendingFile).Split('\n');
            if (lines.Length < 2 || lines[^1].Length != 0) throw Pending("The journal is empty or incomplete.");
            var files = lines.Take(lines.Length - 1).Select(Resolve).ToArray();
            for (var i = files.Length - 1; i >= 0; i--)
            {
                var (live, saved) = files[i];
                if (saved == null) File.Delete(live);
                else File.Copy(saved, live, true);
            }

            File.Delete(PendingFile);
            if (Directory.Exists(BackupDirectory)) Directory.Delete(BackupDirectory, true);
            Debug.Log($"[Lean] Put back {files.Length} patched file(s).");

            (string live, string saved) Resolve(string line)
            {
                var parts = line.Split('\t');
                if (parts.Length != 5 || parts[0] is not ("A" or "R"))
                    throw Pending("An old or incomplete record cannot identify the original package folder.");
                if (!packages.TryGetValue(parts[1], out var package) || !PackagePatch.CanPatch(package) ||
                    package.version != parts[3] || package.resolvedPath != parts[4] || !Directory.Exists(package.resolvedPath))
                    throw Pending($"The original package '{parts[1]}@{parts[3]}' is unavailable at '{parts[4]}'.");
                var relative = PackagePatch.Safe(parts[2]);
                var saved = parts[0] == "R" ? Path.Combine(BackupDirectory, package.name, relative) : null;
                if (saved != null && !File.Exists(saved)) throw Pending($"Missing backup '{saved}'.");
                return (Path.Combine(package.resolvedPath, relative), saved);
            }

            static InvalidDataException Pending(string reason) => new(
                $"[Lean] {reason} Check '{PendingFile}' and '{BackupDirectory}' before building. " +
                "Retry Undo this build's patches with the original packages, or restore R files and remove A files " +
                "manually in reverse order, then move the journal and backups out of the way.");
        }
    }

    /// <summary>The one thing the package does on a domain reload, so its two stores keep their order.</summary>
    /// <remarks>
    /// <para>
    /// Undoes a build that died before it could undo itself, then puts the permanent patches back on. A
    /// project with neither only probes the journal, backup and permanent patch paths.
    /// </para>
    /// <para>
    /// This is an asset postprocessor rather than an <see cref="InitializeOnLoadMethodAttribute"/> because
    /// a callback taking <c>didDomainReload</c> is the only load-time hook that meets all three
    /// conditions: Unity runs it after asset import finishes, where the package list is queryable at last;
    /// it runs on every domain reload, even one that imported nothing; and it runs synchronously, which a
    /// <c>-batchmode</c> run that quits after one method never promised the next editor tick would.
    /// </para>
    /// </remarks>
    internal sealed class PatchReload : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved,
            string[] movedFrom, bool didDomainReload)
        {
            if (didDomainReload) PermanentPatches.InEditor();
        }
    }
}
