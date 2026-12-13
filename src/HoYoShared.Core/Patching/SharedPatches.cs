using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace HoYoShared.Core;

// Undo data is durable before any live byte changes. Directory transactions decide
// whether recovery restores old bytes or retires the undo after a successful switch.
internal sealed class SharedPatches(Settings settings) : IDisposable
{
    const string Marker = ".hoyo-patches.json";
    readonly Dictionary<string, Hashes.VerifiedFile> verifiedFiles = new(StringComparer.Ordinal);
    string Root => Paths.Safe(settings.DataDir, "patches");
    string Journal => Paths.Safe(Root, "journal.json");
    string Records => Paths.Safe(Root, "journal.records");
    internal sealed record Reference(string Client, string Name);
    internal sealed record Range(long Offset, long Size);
    internal sealed record Plan(Entry Previous, Entry Latest, Reference[] References, string Identity, string Fingerprint, long ChangeTime, string? SourceKey, uint Links, Chunk[] Changes, Range[] Ranges)
    {
        public long UndoBytes => Ranges.Sum(range => range.Size);
    }
    sealed record Record(string Previous, string Latest, long Size, string Identity, Reference[] References, Range[] Ranges, string UndoDigest);
    sealed record State(string Tool, int Schema, string Game, string Transaction, List<Record> Records);
    sealed record Envelope(string Payload, string Digest);
    string Pool(string digest) => Paths.Safe(settings.SharedDir, "objects/" + digest[..2] + "/" + digest + ".asset");
    string Undo(string transaction, int index) => Paths.Safe(Root, transaction + "-" + index + ".undo");
    string ClientPath(Reference reference) => Paths.Safe(settings.ClientDirectory(reference.Client), reference.Name);
    void KnownLinks(Record record, Native.FileInfo info, string transaction)
    {
        var layout = new WorkspaceLayout(settings);
        var paths = record.References.SelectMany(reference => new[] { ClientPath(reference),
            Paths.Safe(layout.Stage(reference.Client), reference.Name), Paths.Safe(layout.Backup(transaction, reference.Client), reference.Name) })
            .Concat([Pool(record.Previous), Pool(record.Latest)]).Distinct(StringComparer.OrdinalIgnoreCase);
        if (paths.Count(path => Native.TryStat(path)?.Id == info.Id) != info.Links)
            throw new IOException("共享文件包含未识别的引用，请保留恢复数据。");
    }
    void ClearUndo(string transaction)
    {
        foreach (string file in Directory.EnumerateFiles(Root, transaction + "-*.undo"))
        {
            string name = Path.GetFileNameWithoutExtension(file)[(transaction.Length + 1)..];
            if (int.TryParse(name, out int index) && index >= 0 && name == index.ToString(System.Globalization.CultureInfo.InvariantCulture))
            { string safe = Paths.Safe(Root, Path.GetFileName(file)); Independent(safe); Native.DeleteName(safe); }
        }
    }
    bool Owned(bool create)
    {
        string marker = Paths.Safe(Root, Marker);
        if (File.Exists(marker))
        {
            if (Json.Read<PoolMarker>(marker) is not { Tool: "HoYoSharedPatches", Schema: 1 } owner || owner.GameId != settings.GameId)
                throw new IOException("局部更新记录归属不匹配。");
            return true;
        }
        if (Directory.Exists(Root) && Directory.EnumerateFileSystemEntries(Root).Any())
            throw new IOException("局部更新目录包含无法识别的文件。");
        if (!create)
            return false;
        Json.Write(marker, new PoolMarker("HoYoSharedPatches", 1, settings.GameId), durable: true);
        return true;
    }
    static void Independent(string path)
    {
        if (Native.TryStat(path) is { Links: not 1 })
            throw new IOException("局部更新恢复记录不能使用硬链接。");
    }
    void ClearRecords()
    {
        string path = Records;
        Independent(path);
        if (File.Exists(path))
            Native.DeleteName(path);
    }
    string Save(State state)
    {
        Independent(Journal);
        string payload = System.Text.Json.JsonSerializer.Serialize(state, Json.Options);
        var envelope = new Envelope(payload, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))));
        if (System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(envelope, Json.Options).Length > 32 * 1024 * 1024)
            throw new IOException("局部更新记录过大，已停止修改并保留恢复数据。");
        Json.Write(Journal, envelope, durable: true);
        return envelope.Digest;
    }
    State? Load(string? transaction)
    {
        if (!Owned(false) || !File.Exists(Journal))
            return null;
        Independent(Journal);
        if (new FileInfo(Journal).Length > 32L * 1024 * 1024)
            throw new IOException("局部更新记录过大。");
        var envelope = Json.Read<Envelope>(Journal) ?? throw new IOException("局部更新记录无法读取。");
        if (envelope.Payload == null || envelope.Digest != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(envelope.Payload))))
            throw new IOException("局部更新记录校验失败。");
        var state = System.Text.Json.JsonSerializer.Deserialize<State>(envelope.Payload, Json.Options);
        if (state is not { Tool: "HoYoSharedPatches", Schema: 1 } || state.Game != settings.GameId
            || state.Transaction != transaction || !Guid.TryParseExact(state.Transaction, "N", out _) || state.Records == null)
            throw new IOException("局部更新记录与当前事务不匹配，请保留恢复文件。");
        state.Records.AddRange(new PatchJournal(Records, envelope.Digest).Read<Record>());
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in state.Records)
        {
            if (record == null || !Hashes.IsDigest(record.Previous) || !Hashes.IsDigest(record.Latest) || record.Previous == record.Latest
                || record.Size <= 0 || string.IsNullOrEmpty(record.Identity) || !identities.Add(record.Identity)
                || record.UndoDigest is not { Length: 64 } || record.UndoDigest.Any(c => !char.IsAsciiHexDigitLower(c))
                || record.References is not { Length: >= 2 } || record.References.Any(r => r == null)
                || record.References.Select(r => r.Client).Distinct().Count() != record.References.Length || record.Ranges is not { Length: > 0 })
                throw new IOException("局部更新记录字段无效。");
            foreach (var reference in record.References)
            {
                _ = ClientPath(reference);
                if (!settings.Game.CanShare(new Entry { Name = reference.Name }))
                    throw new IOException("局部更新记录包含非共享文件。");
            }
            long end = 0;
            foreach (var range in record.Ranges)
            {
                if (range == null || range.Offset < end || range.Size <= 0 || range.Offset > record.Size - range.Size)
                    throw new IOException("局部更新恢复范围无效。");
                end = range.Offset + range.Size;
            }
        }
        return state;
    }
    public IReadOnlyList<Plan> PlanUpdate(IReadOnlyDictionary<string, Manifest> metadata, Hashes hashes, Transaction transaction, CancellationToken token)
    {
        var layout = new WorkspaceLayout(settings);
        var previous = settings.Clients.ToDictionary(client => client.Id, client =>
            Json.ReadCache<Manifest>(layout.Manifest(client.Id))?.Files.ToDictionary(entry => settings.Game.Normalize(entry.Name), StringComparer.OrdinalIgnoreCase));
        var plans = new List<Plan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var groups = settings.Clients.SelectMany(client => metadata[client.Id].Files.Where(settings.Game.CanShare)
            .Select(entry => (Client: client.Id, Entry: entry))).GroupBy(item => settings.Game.Normalize(item.Entry.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var files = group.OrderBy(item => item.Client == "cn" ? 0 : 1).ToArray();
            if (files.Length < 2 || files.Select(item => item.Client).Distinct().Count() != files.Length)
                continue;
            var latest = files[0].Entry;
            var old = previous[files[0].Client]?.GetValueOrDefault(group.Key);
            if (old == null || latest.Md5 == old.Md5 || latest.Size != old.Size || latest.Size <= 0
                || files.Any(item => item.Entry.Md5 != latest.Md5 || item.Entry.Size != latest.Size
                    || previous[item.Client]?.GetValueOrDefault(group.Key) is not { } prior || prior.Md5 != old.Md5 || prior.Size != old.Size))
                continue;
            ManifestParser.Validate(old);
            ManifestParser.Validate(latest);
            var before = old.Chunks.OrderBy(chunk => chunk.Offset).ToArray();
            var after = latest.Chunks.OrderBy(chunk => chunk.Offset).ToArray();
            if (before.Length != after.Length || before.Any(chunk => chunk.Size <= 0)
                || before.Where((chunk, i) => chunk.Offset != after[i].Offset || chunk.Size != after[i].Size).Any())
                continue;
            var ranges = new List<Range>();
            var changes = after.Where((chunk, i) => chunk.Size > 0 && chunk.Md5 != before[i].Md5).ToArray();
            foreach (var chunk in changes)
            {
                if (ranges.Count > 0 && ranges[^1].Offset + ranges[^1].Size == chunk.Offset)
                    ranges[^1] = ranges[^1] with { Size = ranges[^1].Size + chunk.Size };
                else
                    ranges.Add(new(chunk.Offset, chunk.Size));
            }
            long undo = ranges.Sum(range => range.Size);
            if (undo == 0 || undo >= latest.Size - undo || Path.Exists(Pool(latest.Md5)))
                continue;
            string path = Pool(old.Md5);
            var info = Native.TryStat(path);
            int staged = files.Count(item => Json.Read<StageMarker>(Paths.Safe(layout.Stage(item.Client), WorkspaceLayout.StageMarker))
                is { Tool: WorkspaceLayout.MarkerTool } marker && marker.GameId == settings.GameId && marker.Transaction == transaction.Id && marker.Region == item.Client
                && Native.TryStat(Paths.Safe(layout.Stage(item.Client), item.Entry.Name))?.Id == info?.Id);
            if (info == null || info.Length != old.Size || info.Links != files.Length + staged + 1
                || (File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.SparseFile)) != 0
                || files.Any(item => Native.TryStat(Paths.Safe(settings.ClientDirectory(item.Client), item.Entry.Name))?.Id != info.Id)
                || !seen.Add(info.Id))
                continue;
            using var verified = hashes.OpenForVerification(path, old, token);
            bool? known = verified?.KnownMatch();
            if (verified == null || known == false || verified.Identity != info.Id || Native.Stat(path).Fingerprint != info.Fingerprint)
                continue;
            plans.Add(new(old, latest, files.Select(item => new Reference(item.Client, item.Entry.Name)).ToArray(), info.Id, info.Fingerprint, Native.ChangeTime(path),
                known == true && verified.Key?.StartsWith("usn:", StringComparison.Ordinal) == true ? verified.Key : null, info.Links, changes, ranges.ToArray()));
        }
        return plans;
    }
    static async Task<string> Digest(FileStream file)
    {
        file.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockPipeline.PageSize);
        try
        {
            int count;
            while ((count = await file.ReadAsync(buffer).ConfigureAwait(false)) != 0)
                hash.AppendData(buffer, 0, count);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    static async Task CopyRange(FileStream source, long offset, FileStream destination, long target, long size, byte[] buffer, CancellationToken token)
    {
        long done = 0;
        while (done < size)
        {
            int wanted = (int)Math.Min(buffer.Length, size - done);
            int count = await RandomAccess.ReadAsync(source.SafeFileHandle, buffer.AsMemory(0, wanted), offset + done, token);
            if (count == 0)
                throw new InvalidDataException("局部更新备份数据不完整。");
            await RandomAccess.WriteAsync(destination.SafeFileHandle, buffer.AsMemory(0, count), target + done, token);
            done += count;
        }
    }
    public async Task<IReadOnlyList<Plan>> Apply(IReadOnlyList<Plan> plans, string transaction, Hashes hashes, IoScheduler io,
        Func<Entry, Chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task>, CancellationToken, Task> transfer,
        Action beforeWrite, Action<string> boundary, StageProgress progress, CancellationToken token)
    {
        if (plans.Count == 0)
            return [];
        var applied = new List<Plan>();
        Owned(true);
        if (File.Exists(Journal))
            throw new IOException("请先恢复上次局部更新。");
        ClearUndo(transaction);
        ClearRecords();
        var state = new State("HoYoSharedPatches", 1, settings.GameId, transaction, []);
        var journal = new PatchJournal(Records, Save(state));
        using var tracker = new UsnTracker();
        await using var prefetch = new PatchPrefetch(plans, io, transfer, token);
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            beforeWrite();
            string path = Pool(plan.Previous.Md5);
            long undoBytes = plan.UndoBytes;
            FileStream? owned = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
            var file = owned;
            try
            {
                var info = Native.Stat(file.SafeFileHandle);
                if (info.Fingerprint != plan.Fingerprint || info.Id != plan.Identity || info.Links != plan.Links
                    || plan.References.Any(reference => Native.TryStat(ClientPath(reference))?.Id != info.Id)
                    || Path.Exists(Pool(plan.Latest.Md5)))
                    throw new IOException("共享文件在准备局部更新后发生变化，请重新检查。");
                if (Native.ChangeTime(file.SafeFileHandle) != plan.ChangeTime)
                {
                    file.Dispose();
                    hashes.Matches(path, plan.Previous, true, token);
                    throw new IOException("共享文件在准备局部更新后发生变化，请重新检查。");
                }
                using var payloads = await prefetch.Next();
                bool fast = payloads != null;
                using var targetHash = fast ? IncrementalHash.CreateHash(HashAlgorithmName.MD5) : null;
                string? targetDigest = null;
                progress.Bytes("校验局部更新来源 " + plan.Latest.Name, 0, plan.Previous.Size, true);
                bool trusted = plan.SourceKey != null && tracker.Probe(file.SafeFileHandle, path).Key == plan.SourceKey;
                string undoPath = Undo(transaction, state.Records.Count);
                bool sourceValid = true;
                using (var backup = new FileStream(undoPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous))
                {
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using var original = trusted ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(fast ? PatchPayloads.ScanBytes : BlockPipeline.PageSize);
                    long offset = 0;
                    int dirty = 0;
                    try
                    {
                        // When a full source check is necessary, capture undo during that
                        // same pass instead of reading the dirty regions a second time.
                        foreach (var range in fast || !trusted ? [new Range(0, plan.Previous.Size)] : plan.Ranges)
                        {
                            long position = range.Offset, end = range.Offset + range.Size;
                            while (position < end)
                            {
                                int wanted = (int)Math.Min(buffer.Length, end - position);
                                int count = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(0, wanted), position, token);
                                if (count == 0)
                                    throw new InvalidDataException("局部更新来源不完整。");
                                Task? oldHash = fast && original != null && plan.Previous.Size >= PatchPayloads.ParallelHashMinimumBytes && Environment.ProcessorCount > 1
                                    ? Task.Run(() => original.AppendData(buffer, 0, count)) : null;
                                try
                                {
                                    if (oldHash == null)
                                        original?.AppendData(buffer, 0, count);
                                    payloads?.Append(targetHash!, buffer, count, position);
                                    while (dirty < plan.Ranges.Length && plan.Ranges[dirty].Offset < position + count)
                                    {
                                        var changed = plan.Ranges[dirty];
                                        long from = Math.Max(position, changed.Offset), to = Math.Min(position + count, changed.Offset + changed.Size);
                                        var bytes = buffer.AsMemory((int)(from - position), (int)(to - from));
                                        await RandomAccess.WriteAsync(backup.SafeFileHandle, bytes, offset, token);
                                        hash.AppendData(bytes.Span);
                                        offset += bytes.Length;
                                        if (to == changed.Offset + changed.Size)
                                            dirty++;
                                        else
                                            break;
                                    }
                                }
                                finally { if (oldHash != null) await oldHash.ConfigureAwait(false); }
                                position += count;
                                bool scan = fast || !trusted;
                                progress.Bytes(scan ? "校验并保存恢复数据 " + plan.Latest.Name : "保存恢复数据 " + plan.Latest.Name,
                                    scan ? position : offset, scan ? plan.Previous.Size : undoBytes);
                            }
                        }
                        if (original != null && Convert.ToHexStringLower(original.GetHashAndReset()) != plan.Previous.Md5)
                        {
                            file.Dispose();
                            // Refresh the actual content digest before normal rebuilding.
                            hashes.Matches(path, plan.Previous, true, token);
                            sourceValid = false;
                        }
                        if (sourceValid)
                        {
                            if (targetHash != null)
                            {
                                targetDigest = Convert.ToHexStringLower(targetHash.GetHashAndReset());
                                if (targetDigest != plan.Latest.Md5)
                                    throw new InvalidDataException("局部更新文件校验失败。");
                            }
                            backup.Flush(true);
                            string digest = Convert.ToHexStringLower(hash.GetHashAndReset());
                            state.Records.Add(new(plan.Previous.Md5, plan.Latest.Md5, plan.Latest.Size, plan.Identity, plan.References, plan.Ranges, digest));
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                if (!sourceValid)
                {
                    Native.DeleteName(undoPath);
                    continue;
                }
                journal.Append(state.Records[^1]);
                boundary("patch-backed-up");
                long written = 0;
                async Task Write(Chunk chunk, long offset, ReadOnlyMemory<byte> bytes, CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested();
                    beforeWrite();
                    var current = Native.Stat(file.SafeFileHandle);
                    if (offset < 0 || offset > chunk.Size - bytes.Length || current.Links != plan.Links)
                        throw new IOException("局部更新写入范围或共享引用发生变化。");
                    KnownLinks(state.Records[^1], current, transaction);
                    await RandomAccess.WriteAsync(file.SafeFileHandle, bytes, chunk.Offset + offset, ct);
                    written += bytes.Length;
                    progress.Bytes($"更新共享资源 {plan.Latest.Name}", written, undoBytes);
                    boundary("patch-written");
                }
                if (payloads != null)
                    await payloads.Write(Write, token);
                else
                    foreach (var chunk in plan.Changes)
                    {
                        using var lease = await io.Reserve(checked(chunk.Size * 2), token);
                        await transfer(plan.Latest, chunk, (offset, bytes, ct) => Write(chunk, offset, bytes, ct), token);
                    }
                file.Flush(true);
                boundary("patch-flushed");
                progress.Report("校验更新结果：" + plan.Latest.Name, true);
                Hashes.VerifiedFile? pin;
                if (payloads != null)
                {
                    await payloads.Verify(file, (done, total) => progress.Bytes($"复核写入区域 {plan.Latest.Name}", done, total), token);
                    pin = hashes.HoldPatched(file, path, plan.Latest, targetDigest!, token);
                    owned = null;
                }
                else
                {
                    file.Dispose();
                    pin = hashes.VerifyForPublish(path, plan.Latest, true, token);
                }
                if (pin == null)
                    throw new InvalidDataException("局部更新文件校验失败。");
                if (pin.Identity != plan.Identity)
                { pin.Dispose(); throw new IOException("共享文件在校验期间被替换。"); }
                verifiedFiles.Add(plan.Identity, pin);
                applied.Add(plan);
                boundary("patch-verified");
            }
            finally { owned?.Dispose(); }
        }
        return applied;
    }
    public void Finish(string? transaction, bool committed, Action beforeWrite, Action<string>? boundary = null)
    {
        if (!committed)
            Dispose();
        var state = Load(transaction);
        if (state == null)
        {
            if (transaction != null && Guid.TryParseExact(transaction, "N", out _) && Directory.Exists(Root))
            {
                ClearRecords();
                ClearUndo(transaction);
            }
            return;
        }
        beforeWrite();
        var protectedFiles = new List<FileStream>();
        try
        {
            // Verify every undo payload and file identity before restoring any bytes.
            foreach (var (record, index) in state.Records.Select((record, index) => (record, index)))
            {
                string path = Pool(record.Previous), next = Pool(record.Latest);
                var info = Native.TryStat(path);
                if (info == null && !committed || info != null && (info.Id != record.Identity || info.Length != record.Size))
                    throw new IOException("待恢复的共享文件身份发生变化，请保留恢复数据。");
                if (info != null)
                    KnownLinks(record, info, state.Transaction);
                if (committed)
                {
                    if (verifiedFiles.TryGetValue(record.Identity, out var pin))
                    {
                        if (!pin.HasLinks(record.References.Select(ClientPath).Append(next).ToArray()))
                            throw new IOException("共享更新目标在提交期间发生变化。");
                        KnownLinks(record, Native.Stat(next), state.Transaction);
                    }
                    else
                    {
                        var file = new FileStream(next, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous);
                        protectedFiles.Add(file);
                        var current = Native.Stat(file.SafeFileHandle);
                        if (current.Id != record.Identity || current.Length != record.Size
                            || Digest(file).GetAwaiter().GetResult() != record.Latest)
                            throw new IOException("共享更新尚未完整提交，请保留恢复数据。");
                        KnownLinks(record, current, state.Transaction);
                    }
                }
                else
                {
                    string undo = Undo(state.Transaction, index);
                    Independent(undo);
                    var backup = new FileStream(undo, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
                    protectedFiles.Add(backup);
                    if (Native.Stat(backup.SafeFileHandle).Links != 1 || backup.Length != record.Ranges.Sum(range => range.Size)
                        || Convert.ToHexStringLower(SHA256.HashData(backup)) != record.UndoDigest)
                        throw new IOException("局部更新恢复数据校验失败，请保留现有文件。");
                    if (File.Exists(next) && Native.Stat(next).Id != record.Identity)
                        throw new IOException("共享更新目标被其他文件占用，请保留恢复数据。");
                }
            }
            foreach (var (record, index) in state.Records.Select((record, index) => (record, index)).Reverse())
            {
                beforeWrite();
                string path = Pool(record.Previous), next = Pool(record.Latest);
                if (!committed)
                {
                    var backup = protectedFiles[index];
                    using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.RandomAccess))
                    {
                        var current = Native.Stat(file.SafeFileHandle);
                        if (current.Id != record.Identity || current.Length != record.Size)
                            throw new IOException("恢复前共享文件身份发生变化。");
                        KnownLinks(record, current, state.Transaction);
                        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockPipeline.PageSize);
                        long offset = 0;
                        try
                        {
                            foreach (var range in record.Ranges)
                            { CopyRange(backup, offset, file, range.Offset, range.Size, buffer, default).GetAwaiter().GetResult(); offset += range.Size; }
                            file.Flush(true);
                            boundary?.Invoke("patch-restored");
                            if (Digest(file).GetAwaiter().GetResult() != record.Previous)
                                throw new IOException("恢复后的共享文件校验失败，请保留恢复数据。");
                        }
                        finally { ArrayPool<byte>.Shared.Return(buffer); }
                    }
                    if (File.Exists(next))
                        Native.DeleteName(next);
                }
                else if (File.Exists(path))
                {
                    var info = Native.Stat(path);
                    if (info.Id != record.Identity)
                        throw new IOException("共享文件在提交期间发生变化。");
                    KnownLinks(record, info, state.Transaction);
                    Native.DeleteName(path);
                    boundary?.Invoke("patch-retired");
                }
            }
            // Remove the journal first: orphan undo files are harmless and never drive recovery.
            Native.DeleteName(Journal);
            boundary?.Invoke("patch-journal-cleared");
        }
        finally { foreach (var file in protectedFiles) file.Dispose(); Dispose(); }
        ClearRecords();
        ClearUndo(state.Transaction);
    }
    public void Dispose() { foreach (var pin in verifiedFiles.Values) pin.Dispose(); verifiedFiles.Clear(); }
}
