using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;
using PackageSource = UnityEditor.PackageManager.PackageSource;

namespace LightSide.Lean
{
    /// <summary>
    /// One archive of replacement files for an installed package: entry paths are relative to the
    /// package root, and <see cref="ManifestEntry"/> records the package, the version it was written
    /// against, and the digest each replaced file had at that moment.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Whole files, not diffs, so a replacement written against one revision of a file undoes whatever
    /// upstream changed in that file later. Nothing is refused over a version number: a package changes
    /// version far more often than it changes any given file, and refusing would throw away the ordinary
    /// case — a patch release that never touched the patched file — to guard against the rare one. A
    /// version that has moved is reported and the patch is applied.
    /// </para>
    /// <para>
    /// The obvious stronger check is unavailable. Detecting that upstream rewrote a file would need the
    /// digest it had before the patch, and by the time a patch is authored the developer has already
    /// overwritten that file in place — the original is gone. The digest recorded here is of the
    /// replacement, which only tells us whether a file already carries it.
    /// </para>
    /// </remarks>
    internal sealed class PackagePatch
    {
        /// <summary>Name of the manifest inside an archive.</summary>
        /// <remarks>Written into every archive ever produced, so it keeps the name the package had when
        /// the format was settled; renaming it would make every existing patch unreadable to buy
        /// nothing a reader can see.</remarks>
        internal const string ManifestEntry = ".leanbuild-patch.json";

        internal Manifest Data { get; private set; }
        private HashSet<string> shadowed;

        private PackagePatch(string path) => Path = path;

        /// <summary>Where the archive lives.</summary>
        internal string Path { get; }

        /// <summary>Package the archive replaces files in.</summary>
        internal string Package => Data.package;

        /// <summary>Version of that package the replacement was written against.</summary>
        internal string Version => Data.version;

        /// <summary>Paths inside the package this archive replaces.</summary>
        internal IReadOnlyList<string> Entries => Data.files.Where(file => Includes(file.path)).Select(file => file.path).ToArray();

        /// <summary>Reads one archive.</summary>
        /// <exception cref="InvalidDataException">The archive is unreadable, carries no manifest, or
        /// carries no files.</exception>
        internal static PackagePatch Read(string path, bool snapshot, out string digest)
        {
            digest = null;
            using var input = File.OpenRead(path);
            if (snapshot)
            {
                digest = Digest(input);
                input.Position = 0;
            }
            var patch = new PackagePatch(path);
            using var archive = new ZipArchive(input, ZipArchiveMode.Read);

            var entry = archive.GetEntry(ManifestEntry)
                        ?? throw new InvalidDataException(
                            $"'{System.IO.Path.GetFileName(path)}' has no {ManifestEntry}, so the package " +
                            "it was written for is unknown.");
            using var reader = new StreamReader(entry.Open());
            try
            {
                patch.Data = JsonUtility.FromJson<Manifest>(reader.ReadToEnd());
            }
            catch (ArgumentException e)
            {
                throw new InvalidDataException($"Invalid {ManifestEntry}: {e.Message}", e);
            }
            if (patch.Data == null || string.IsNullOrEmpty(patch.Package) || patch.Data.files is not { Length: > 0 })
                throw new InvalidDataException(
                    $"{ManifestEntry} must name a package and the files it replaces.");

            patch.Check(archive, false);
            return patch;
        }

        private void Check(ZipArchive archive, bool contents)
        {
            var names = new HashSet<string>(StringComparer.Ordinal) { ManifestEntry };
            foreach (var file in Data.files)
            {
                if (file == null || string.IsNullOrEmpty(file.sha) || !names.Add(Safe(file.path)) || archive.GetEntry(file.path) is not { } entry)
                    throw new InvalidDataException($"Invalid, missing or repeated file '{file?.path}' in {ManifestEntry}.");
                if (!contents || !Includes(file.path)) continue;
                using var stream = entry.Open();
                if (Digest(stream) != file.sha) throw new InvalidDataException($"'{file.path}' differs from {ManifestEntry}.");
            }
            if (archive.GetEntry(ManifestEntry) == null ||
                archive.Entries.Count(item => !item.FullName.EndsWith("/", StringComparison.Ordinal)) != names.Count)
                throw new InvalidDataException($"The archive contains repeated files or files not listed in {ManifestEntry}.");
        }

        /// <summary>Claims files from the last permanent archive to the first, once per pass.</summary>
        internal void Claim(HashSet<(string, string)> claimed)
        {
            foreach (var file in Data.files)
                if (!claimed.Add((Package, Safe(file.path))))
                    (shadowed ??= new HashSet<string>(StringComparer.Ordinal)).Add(Safe(file.path));
        }

        private bool Includes(string path) => shadowed == null || !shadowed.Contains(Safe(path));

        internal static bool CanPatch(PackageInfo target) => target.source is not (PackageSource.Embedded or PackageSource.Local);

        /// <summary>Why this patch cannot be applied to <paramref name="target"/>, or null when it can.</summary>
        /// <remarks>Only two things stop a patch: a package that is not here, and a package whose source
        /// belongs to the project, where a permanent edit is the honest fix.</remarks>
        internal string Refuse(PackageInfo target)
        {
            if (target == null) return $"'{Package}' is not installed in this project.";
            if (!CanPatch(target))
                return $"'{Package}' is {target.source} — its source belongs to this project, " +
                       "so edit it in place instead of patching it.";
            return null;
        }

        /// <summary>
        /// What the reader should know before this patch is applied to <paramref name="target"/>, or null
        /// when there is nothing to say. A version that has moved on is worth a look and is not an error.
        /// </summary>
        internal string Concern(PackageInfo target) =>
            target.version == Version
                ? null
                : $"written against {Package}@{Version}, installed is {target.version} — " +
                  "if upstream changed these files since, this patch puts the older ones back.";

        /// <summary>Writes the selected files, passing the original path or null for an addition to the build's undo before each write.</summary>
        internal int Apply(PackageInfo target, Action<PackageInfo, string, string> touching = null)
        {
            var written = 0;
            using var archive = ZipFile.OpenRead(Path);
            Check(archive, true);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName == ManifestEntry || entry.FullName.EndsWith("/", StringComparison.Ordinal) || !Includes(entry.FullName))
                    continue;
                var relative = Safe(entry.FullName);
                var destination = System.IO.Path.Combine(target.resolvedPath, relative);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                touching?.Invoke(target, relative, File.Exists(destination) ? destination : null);
                entry.ExtractToFile(destination, true);
                written++;
            }
            return written;
        }

        /// <summary>Whether <paramref name="root"/> already carries this patch's selected files.</summary>
        internal bool AlreadyApplied(string root) => Data.files.All(file =>
        {
            if (!Includes(file.path)) return true;
            var live = System.IO.Path.Combine(root, Safe(file.path));
            return File.Exists(live) && Digest(live) == file.sha;
        });

        /// <summary>Content digest of one file, as recorded in a manifest and recomputed on disk.</summary>
        internal static string Digest(string path)
        {
            using var stream = File.OpenRead(path);
            return Digest(stream);
        }

        internal static string Digest(Stream stream)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }

        /// <summary>Refuses an entry path that would escape the package root.</summary>
        /// <exception cref="InvalidDataException">The path is absolute, rooted, or walks upwards.</exception>
        internal static string Safe(string entry)
        {
            var relative = (entry ?? string.Empty).Replace('\\', '/');
            if (relative.Length == 0 || System.IO.Path.IsPathRooted(relative) ||
                relative.Split('/').Any(part => part is "" or "." or ".."))
                throw new InvalidDataException($"'{entry}' does not stay inside the package.");
            return relative.Replace('/', System.IO.Path.DirectorySeparatorChar);
        }

        [Serializable]
        internal sealed class PatchedFile
        {
            public string path;
            public string sha;
        }

        [Serializable]
        internal sealed class Manifest
        {
            public string package;
            public string version;
            public PatchedFile[] files;
        }
    }
}
