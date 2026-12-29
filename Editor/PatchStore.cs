using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using UnityEngine;
using UnityEditor.PackageManager;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace LightSide.Lean
{
    /// <summary>One dropped file, resolved to the package it belongs to.</summary>
    internal readonly struct PatchSource
    {
        internal PatchSource(PackageInfo package, string relative, string file)
        {
            Package = package;
            Relative = relative;
            File = file;
        }

        /// <summary>The package that owns the file.</summary>
        internal PackageInfo Package { get; }

        /// <summary>Where the file sits inside that package, with forward slashes.</summary>
        internal string Relative { get; }

        /// <summary>The file on disk to read the replacement from.</summary>
        internal string File { get; }
    }

    /// <summary>
    /// One archive in a store, paired with the package it applies to and with whatever stands between
    /// the two.
    /// </summary>
    /// <remarks>
    /// Carries the reasons rather than reporting them, because the same archive is read by a build, by
    /// the permanent pass on every domain reload and by the settings page, and each says what it finds
    /// differently: a build writes its reasons to the console once, the permanent pass would repeat them
    /// on every reload, and the page shows them beside the patch they belong to.
    /// </remarks>
    internal readonly struct StoredPatch
    {
        internal StoredPatch(string path, PackagePatch patch, PackageInfo target, string problem,
            string concern, string snapshot)
        {
            Path = path;
            Patch = patch;
            Target = target;
            Problem = problem;
            Concern = concern;
            Snapshot = snapshot;
        }

        /// <summary>Where the archive lives.</summary>
        internal string Path { get; }

        /// <summary>What the archive holds, or null when it cannot be read.</summary>
        internal PackagePatch Patch { get; }

        /// <summary>The installed package the patch applies to, or null when it is not installed.</summary>
        internal PackageInfo Target { get; }

        /// <summary>Why the patch cannot be applied, or null when it can.</summary>
        internal string Problem { get; }

        /// <summary>What the reader should know before it is applied, or null when there is nothing.</summary>
        internal string Concern { get; }
        internal string Snapshot { get; }

        /// <summary>Whether the patch can be applied to its package as things stand.</summary>
        internal bool Usable => Problem == null;
    }

    /// <summary>
    /// A folder of patch archives: the folder is the list, and it belongs in version control.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Kept beside the project's other settings rather than under <c>Assets</c> so the archives are not
    /// imported, and in the project rather than in a package so a continuous-integration checkout carries
    /// them. There is no separate registry of which patches are active: a patch is active because it is
    /// in the folder, which is one fewer thing to fall out of step.
    /// </para>
    /// <para>
    /// Which folder an archive is in is the whole of what separates a patch that lasts one build from one
    /// that lasts. Nothing inside an archive names its store, so moving the file between the two folders
    /// is how a patch changes scope.
    /// </para>
    /// </remarks>
    internal sealed class PatchStore
    {
        private const string ReplacedDirectory = LeanPaths.Work + "/replaced";

        /// <summary>Patches laid over their packages for the length of a build and taken off afterwards.</summary>
        internal static readonly PatchStore Build = new(LeanPaths.BuildPatches);

        /// <summary>
        /// Patches that stay on their packages, put back whenever Unity lays a package down again.
        /// </summary>
        internal static readonly PatchStore Permanent = new(LeanPaths.PermanentPatches);

        private PatchStore(string directory) => Directory = directory;

        /// <summary>Where this store's archives live, relative to the project folder.</summary>
        internal string Directory { get; }

        /// <summary>Every archive in the folder, by name; empty when the folder is absent.</summary>
        private IReadOnlyList<string> Paths()
        {
            LeanPaths.Adopt();
            return System.IO.Directory.Exists(Directory)
                ? System.IO.Directory.GetFiles(Directory, "*.zip")
                    .OrderBy(path => path, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
        }

        /// <summary>
        /// Every archive in the folder, read and paired with the package it applies to. An archive that
        /// cannot be read, names a package this project does not have, or is refused comes back with the
        /// reason in <see cref="StoredPatch.Problem"/> rather than being left out.
        /// </summary>
        internal IReadOnlyList<StoredPatch> Read(bool snapshot = false)
        {
            var paths = Paths();
            if (paths.Count == 0) return Array.Empty<StoredPatch>();

            var packages = PackageInfo.GetAllRegisteredPackages()
                .ToDictionary(package => package.name, StringComparer.Ordinal);
            var stored = new List<StoredPatch>(paths.Count);
            foreach (var path in paths)
            {
                PackagePatch patch;
                string digest = null;
                try
                {
                    patch = PackagePatch.Read(path, snapshot, out digest);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    stored.Add(new StoredPatch(path, null, null, e.Message, null, digest));
                    continue;
                }

                packages.TryGetValue(patch.Package, out var target);
                var problem = patch.Refuse(target);
                stored.Add(new StoredPatch(path, patch, target, problem,
                    problem == null ? patch.Concern(target) : null, digest));
            }
            return stored;
        }

        /// <summary>
        /// Resolves a path as it arrives from a drag — the asset path the Project window supplies, or the
        /// filesystem path a file manager supplies — into the package that owns it. Null when the file
        /// belongs to no installed package.
        /// </summary>
        internal static PatchSource? Resolve(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            var asset = path.Replace('\\', '/');
            if (asset.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = PackageInfo.FindForAssetPath(asset);
                if (package == null) return null;
                var relative = asset.Substring(package.assetPath.Length).TrimStart('/');
                var file = Path.Combine(package.resolvedPath, relative.Replace('/', Path.DirectorySeparatorChar));
                return System.IO.File.Exists(file) ? new PatchSource(package, relative, file) : null;
            }

            var full = Path.GetFullPath(path);
            if (!System.IO.File.Exists(full)) return null;
            PackageInfo best = null;
            foreach (var package in PackageInfo.GetAllRegisteredPackages())
            {
                var root = Path.GetFullPath(package.resolvedPath);
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (best == null || root.Length > Path.GetFullPath(best.resolvedPath).Length) best = package;
            }
            if (best == null) return null;
            var inside = full.Substring(Path.GetFullPath(best.resolvedPath).Length)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace('\\', '/');
            return new PatchSource(best, inside, full);
        }

        /// <summary>
        /// Adds <paramref name="sources"/> to the archive for the package that owns them, creating it
        /// when this is the first patched file and replacing an entry that is already there. Returns
        /// where the archive lives.
        /// </summary>
        /// <exception cref="ArgumentException">Nothing to add, or the files do not all come from one
        /// package.</exception>
        internal string Add(IReadOnlyList<PatchSource> sources)
        {
            if (sources == null || sources.Count == 0)
                throw new ArgumentException("No files to patch.", nameof(sources));

            var package = sources[0].Package;
            foreach (var source in sources)
                if (source.Package.name != package.name)
                    throw new ArgumentException(
                        "Every file in one patch must come from the same package.", nameof(sources));

            LeanPaths.Adopt();
            System.IO.Directory.CreateDirectory(Directory);
            var path = PathFor(package.name, package.version);

            var existing = File.Exists(path) ? PackagePatch.Read(path, false, out _) : null;
            if (existing != null && (existing.Package != package.name || existing.Version != package.version))
                throw new InvalidDataException($"'{path}' belongs to {existing.Package}@{existing.Version}.");
            var files = existing?.Data.files.ToList() ?? new List<PackagePatch.PatchedFile>();
            Update(path, existing != null, archive =>
            {
                foreach (var source in sources)
                {
                    archive.GetEntry(source.Relative)?.Delete();
                    var entry = archive.CreateEntryFromFile(source.File, source.Relative);
                    using var captured = entry.Open();
                    files.RemoveAll(file => file.path == source.Relative);
                    files.Add(new PackagePatch.PatchedFile
                    {
                        path = source.Relative,
                        sha = PackagePatch.Digest(captured),
                    });
                }
                Write(archive, package.name, package.version, files.OrderBy(file => file.path, StringComparer.Ordinal).ToArray());
            });
            return path;
        }

        /// <summary>Drops one file or the whole archive only while it still holds what the settings page showed.</summary>
        internal static void Remove(StoredPatch stored, string relative)
        {
            var path = stored.Path;
            if (stored.Snapshot == null || PackagePatch.Digest(path) != stored.Snapshot)
                throw new InvalidDataException($"Cannot confirm '{path}' is unchanged. Check the refreshed file list.");
            if (relative == null || stored.Patch.Data.files.Length == 1)
            {
                File.Delete(path);
                return;
            }

            Update(path, true, archive =>
            {
                var entry = archive.GetEntry(relative) ?? throw new InvalidDataException($"Missing '{relative}' in '{path}'.");
                entry.Delete();
                Write(archive, stored.Patch.Package, stored.Patch.Version,
                    stored.Patch.Data.files.Where(file => file.path != relative).ToArray());
            });
        }

        /// <summary>
        /// Takes a patched package's folder away so Unity lays the untouched files down again, and asks it to.
        /// Returns whether the folder could be deleted; a native library the Editor has loaded keeps it, and
        /// the Editor runs that copy until it restarts.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The fix a developer makes lives in the archive from the moment it is captured, so the copy they
        /// edited inside the package folder has done its job and is only in the way — it is what the editor
        /// compiles, and it is not what a colleague or a build machine will have.
        /// </para>
        /// <para>
        /// The folder is moved out whole before anything is deleted, so a refusal leaves the package intact:
        /// Windows moves a folder holding a loaded library, and refuses one holding an open file. Starting
        /// the Editor does not lay down a package that lost files; only a resolve does.
        /// </para>
        /// </remarks>
        /// <exception cref="InvalidOperationException">The package's source belongs to the project, where
        /// there is nothing to restore it from.</exception>
        /// <exception cref="IOException">A program holds a file of the package open; nothing was changed.</exception>
        internal static bool RestorePackage(PackageInfo package)
        {
            if (!PackagePatch.CanPatch(package))
                throw new InvalidOperationException(
                    $"'{package.name}' is {package.source} — its files are this project's own, " +
                    "so Unity has no untouched copy to put back.");

            var root = Path.GetFullPath(package.resolvedPath);
            var replaced = Path.Combine(ReplacedDirectory, Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(ReplacedDirectory);
            if (System.IO.Directory.Exists(root)) System.IO.Directory.Move(root, replaced);
            Client.Resolve();

            foreach (var folder in System.IO.Directory.GetDirectories(ReplacedDirectory))
                try
                {
                    System.IO.Directory.Delete(folder, true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return !System.IO.Directory.Exists(replaced);
        }

        private string PathFor(string package, string version) =>
            Path.Combine(Directory, $"{package}@{version}.zip");

        private static void Update(string path, bool exists, Action<ZipArchive> edit)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (exists) File.Copy(path, temporary);
                using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Update)) edit(archive);
                PackagePatch.Read(temporary, false, out _);
                if (exists) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        private static void Write(ZipArchive archive, string package, string version, PackagePatch.PatchedFile[] files)
        {
            var manifest = new PackagePatch.Manifest { package = package, version = version, files = files };
            archive.GetEntry(PackagePatch.ManifestEntry)?.Delete();
            var entry = archive.CreateEntry(PackagePatch.ManifestEntry);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(JsonUtility.ToJson(manifest, true));
        }
    }
}
