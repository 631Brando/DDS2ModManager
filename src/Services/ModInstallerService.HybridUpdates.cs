namespace DDS2ModManager.Services;

public partial class ModInstallerService
{
    /// Parts installed from one archive share a release unless a companion declares its own source.
    public bool RequiresHybridArchive(ModInfo selected)
    {
        if (selected.Type is not (ModType.LogicMod or ModType.PatchMod or ModType.LuaMod)
            || string.IsNullOrWhiteSpace(selected.SourcePath))
            return false;

        var key = NexusModMatcher.KeyForInstalled(selected.Name);
        return key.Length > 0 && _registry.Mods.Any(part =>
            (selected.Type == ModType.LuaMod
                ? part.Type is ModType.LogicMod or ModType.PatchMod
                : part.Type == ModType.LuaMod) &&
            NexusModMatcher.KeyForInstalled(part.Name) == key &&
            string.Equals(part.SourcePath, selected.SourcePath, StringComparison.OrdinalIgnoreCase) &&
            (part.UpdateSource is not { IsUsable: true } partSource ||
                string.Equals(partSource.DeclaredUrl, selected.UpdateSource?.DeclaredUrl, StringComparison.OrdinalIgnoreCase)));
    }

    /// Replaces the pak and Lua parts together. The selected row supplies the update source;
    /// both archive parts must match its installed name before any files are moved.
    public async Task<IReadOnlyList<ModInfo>> UpdateHybridAsync(
        string sourcePath, PreparedInstall prepared, ModInfo selected, ModBackupService? backups = null)
    {
        try
        {
            var parts = await Task.Run(() => prepared.DestinationParts
                .Select(root => (Root: root, Analysis: _analyzer.Analyze(root))).ToArray());
            foreach (var warning in parts.SelectMany(p => p.Analysis.Warnings))
                LoggingService.Instance.Warn(warning);

            var paks = parts.Where(p => IsPakKind(p.Analysis.Type)).ToArray();
            var luas = parts.Where(p => p.Analysis.Type == ModType.LuaMod).ToArray();
            if (parts.Length != 2 || paks.Length != 1 || luas.Length != 1 || paks[0].Analysis.ParseFailed)
                throw new InvalidDataException("Expected one readable pak part and one Lua part.");
            var pak = paks[0];
            var lua = luas[0];

            var key = NexusModMatcher.KeyForInstalled(selected.Name);
            var sharedName = SharedPartName(prepared.DestinationParts);
            if (key.Length == 0 || parts.Any(p => NexusModMatcher.KeyForInstalled(
                    sharedName ?? InferModName(p.Root, p.Analysis.Type, false) ?? "") != key))
                throw new InvalidDataException("The archive parts do not both match the installed mod name.");

            var registryBefore = _registry.Mods.ToArray();
            // The old pak row is matched on the new pak's exact type first. Only when there is no
            // such row does the other pak kind count: a pak that gains a ModActor turns a PatchMod
            // into a LogicMod between versions, and that old row must still be the one replaced -
            // or both paks stay mounted. Not both kinds at once: "MyMod_P" reduces to the same key
            // as "MyMod", and a separate patch mod by that name is not this mod's pak half.
            var sameKey = registryBefore.Where(m => NexusModMatcher.KeyForInstalled(m.Name) == key).ToArray();
            var oldPaks = sameKey.Where(m => m.Type == pak.Analysis.Type).ToArray();
            if (oldPaks.Length == 0) oldPaks = sameKey.Where(m => IsPakKind(m.Type)).ToArray();
            var previous = oldPaks.Concat(sameKey.Where(m => m.Type == ModType.LuaMod)).ToArray();
            if (!previous.Contains(selected) || previous.GroupBy(m => IsPakKind(m.Type)).Any(g => g.Count() > 1) ||
                previous.Any(m => m.UpdateSource is { IsUsable: true } source &&
                    !string.Equals(source.RepositoryUrl, selected.UpdateSource?.RepositoryUrl, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("The installed parts could not be matched unambiguously to this update.");

            var pakMod = CreateReplacement(pak.Analysis);
            var luaMod = CreateReplacement(lua.Analysis);
            var pakBaseName = PakBaseName(pak.Root);
            if (pakBaseName == null)
                throw new InvalidDataException("The update has no .pak file.");

            var allPakFiles = Directory.GetFiles(pak.Root, "*", SearchOption.AllDirectories);
            var pakSources = _game.Profile.ContainerExtensions.Select(ext =>
            {
                var matches = allPakFiles.Where(file => string.Equals(
                    Path.GetExtension(file), ext, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || !string.Equals(Path.GetFileNameWithoutExtension(matches[0]),
                        pakBaseName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Expected exactly one {pakBaseName}{ext} in the update.");
                return matches[0];
            }).ToArray();

            if (!UE4SSPresent() && !_game.Profile.InstallableLoaders.HasFlag(ModLoaders.UE4SS))
                throw new InvalidOperationException("Install UE4SS before updating the Lua part.");

            var luaSource = LuaSourceRoot(lua.Root);
            if (!File.Exists(Path.Combine(luaSource, "Scripts", "main.lua")))
                throw new InvalidDataException("The update has no Scripts\\main.lua for its Lua part.");

            pakMod.InstallPath = pakMod.IsEnabled
                ? PakInstallFolder(pak.Root, pakMod.Type == ModType.LogicMod ? _game.LogicModsPath : _game.PaksPath, pakMod)
                : Path.Combine(_disabledCacheDir, pakMod.Id);
            pakMod.InstallFiles = pakSources.Select(file => Path.Combine(pakMod.InstallPath, Path.GetFileName(file))).ToList();
            luaMod.InstallPath = Path.Combine(_game.UE4SSModsPath, Path.GetFileName(luaSource));
            luaMod.InstallFiles = [luaMod.InstallPath];

            var newParts = new[] { pakMod, luaMod };
            var oldPaths = previous.SelectMany(m => m.InstallFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var newPaths = newParts.SelectMany(m => m.InstallFiles).ToArray();
            var otherPaths = registryBefore.Except(previous).SelectMany(m => m.InstallFiles)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (previous.Any(m => m.InstallFiles.Any(path => m.Type == ModType.LuaMod
                    ? !SamePath(path, m.InstallPath) || !IsStrictlyInside(path, _game.UE4SSModsPath)
                    : Directory.Exists(path) || (!IsStrictlyInside(path, _game.PaksPath) && !IsStrictlyInside(path, _disabledCacheDir)))) ||
                oldPaths.Concat(newPaths).Any(otherPaths.Contains) ||
                newPaths.Any(path => !oldPaths.Contains(path) && (File.Exists(path) || Directory.Exists(path))))
                throw new IOException("The update would replace files shared with another mod or outside its install folders.");

            foreach (var old in previous)
                backups?.Capture(old, "before updating a two-part mod");

            var modsTxt = _game.ModsTxtPath;
            var originalConfig = File.Exists(modsTxt) ? File.ReadAllBytes(modsTxt) : null;
            var saved = new List<(string Original, string Backup, bool IsDirectory)>();
            var written = new List<(string Path, bool IsDirectory)>();
            var suffix = $".dds2mm-update-{Guid.NewGuid():N}";
            try
            {
                // Move each original aside on the same volume. Lua backups sit outside UE4SS's Mods folder.
                foreach (var path in oldPaths)
                {
                    if (File.Exists(path))
                    {
                        File.Move(path, path + suffix);
                        saved.Add((path, path + suffix, false));
                    }
                    else if (Directory.Exists(path))
                    {
                        var backup = Path.Combine(Path.GetDirectoryName(_game.UE4SSModsPath)!, Path.GetFileName(path) + suffix);
                        Directory.Move(path, backup);
                        saved.Add((path, backup, true));
                    }
                }

                Directory.CreateDirectory(pakMod.InstallPath);
                foreach (var (source, target) in pakSources.Zip(pakMod.InstallFiles))
                {
                    written.Add((target, false));
                    File.Copy(source, target);
                }

                written.Add((luaMod.InstallPath, true));
                CopyDirectoryRecursive(luaSource, luaMod.InstallPath);
                if (!luaMod.IsEnabled)
                    File.Delete(Path.Combine(luaMod.InstallPath, "enabled.txt"));

                var newLuaName = Path.GetFileName(luaMod.InstallPath);
                var oldLua = previous.SingleOrDefault(m => m.Type == ModType.LuaMod);
                if (oldLua != null && !string.Equals(Path.GetFileName(oldLua.InstallPath), newLuaName, StringComparison.OrdinalIgnoreCase))
                    _lua.RemoveEntry(_game, Path.GetFileName(oldLua.InstallPath));
                _lua.SetEnabled(_game, newLuaName, luaMod.IsEnabled);

                _registry.Mods.RemoveAll(m => previous.Contains(m));
                _registry.Mods.AddRange(newParts);
                _registry.Save();
            }
            catch
            {
                _registry.Mods.Clear();
                _registry.Mods.AddRange(registryBefore);
                foreach (var (path, isDirectory) in written.AsEnumerable().Reverse())
                    TryCleanup(() => DeletePath(path, isDirectory), path);
                foreach (var (original, backup, isDirectory) in saved)
                    TryCleanup(() =>
                    {
                        if (isDirectory) Directory.Move(backup, original);
                        else File.Move(backup, original);
                    }, backup);
                TryCleanup(() =>
                {
                    if (originalConfig == null) File.Delete(modsTxt);
                    else if (!File.Exists(modsTxt) || !File.ReadAllBytes(modsTxt).SequenceEqual(originalConfig))
                        File.WriteAllBytes(modsTxt, originalConfig);
                }, modsTxt);
                throw;
            }

            foreach (var (_, backup, isDirectory) in saved)
                TryCleanup(() => DeletePath(backup, isDirectory), backup);
            return newParts;

            ModInfo CreateReplacement(ModAnalysisResult analysis)
            {
                var old = previous.SingleOrDefault(m => IsPakKind(m.Type) == IsPakKind(analysis.Type));
                var name = old?.Name ?? $"{sharedName ?? selected.Name} ({analysis.Type})";
                var replacement = CreateMod(sourcePath, analysis, name);
                if (old != null)
                {
                    replacement.Id = old.Id;
                    replacement.InstalledUpdateUrl = old.InstalledUpdateUrl ?? old.ModUpdateUrl;
                    replacement.IsFavourite = old.IsFavourite;
                    replacement.Notes = old.Notes;
                    replacement.Tags = old.Tags;
                    replacement.NexusLink = old.NexusLink;
                }
                replacement.IsEnabled = old?.IsEnabled ?? selected.IsEnabled;
                replacement.IsInstalled = true;
                return replacement;
            }
        }
        finally
        {
            if (prepared.IsTempExtraction)
                TryCleanup(() => Directory.Delete(prepared.ExtractedRoot, true), prepared.ExtractedRoot);
        }
    }

    private static bool IsPakKind(ModType type) => type is ModType.LogicMod or ModType.PatchMod;

    private static void DeletePath(string path, bool isDirectory)
    {
        if (!isDirectory) File.Delete(path);
        else if (Directory.Exists(path)) Directory.Delete(path, true);
    }

    private static void TryCleanup(Action action, string path)
    {
        try { action(); }
        catch (Exception ex) { LoggingService.Instance.Warn($"Couldn't clean up or restore '{path}': {ex.Message}"); }
    }
}
