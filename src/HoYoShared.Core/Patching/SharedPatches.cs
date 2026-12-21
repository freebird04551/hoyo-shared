using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HoYoShared.Core;

// Undo data is durable before any live byte changes. Directory transactions decide
// whether recovery restores old bytes or retires the undo after a successful switch.
internal sealed class SharedPatches(Workspace settings) : IDisposable
{
    const string PatchTool = "HoYoSharedPatches";
    readonly Dictionary<string, Hashes.VerifiedFile> verifiedFiles = new(StringComparer.Ordinal);
    readonly WorkspaceLayout layout = settings.Layout;
    string Root => settings.Layout.Patches;
    string Journal => layout.PatchJournal;
    string Finished => Paths.Safe(Root, "journal.finished");
    string Records => layout.PatchRecords;
    sealed record Record(string Previous, string Latest, long Size, string Identity, PatchReference[] References, PatchRange[] Ranges, string UndoDigest)
    {
        [System.Text.Json.Serialization.JsonIgnore] public Dictionary<long, PatchRange> Pages { get; } = [];
    }
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    sealed record Header(string Tool, int Schema, string Game, string Transaction);
    sealed record Recovery(string Transaction, IReadOnlyList<Record> Records, bool Finished, string HeaderId,
        string? LogFingerprint, Dictionary<string, (string? Id, string? Digest)> Backups);
    readonly Dictionary<string, Native.FileStamp> verifiedBackups = [];
    sealed record Envelope(string Payload, string Digest);
    string Undo(string transaction, int index) => Paths.Safe(Root, transaction + "-" + index + ".undo");
    string Pending(string transaction) => Paths.Safe(Root, transaction + ".pending");
    string ClientPath(PatchReference reference) => Paths.Safe(settings.ClientDirectory(reference.Client), reference.Name);
    void KnownLinks(Record record, Native.FileInfo info, string transaction)
    {
        var paths = record.References.SelectMany(reference => new[] { ClientPath(reference),
            Paths.Safe(layout.Stage(reference.Client), reference.Name), Paths.Safe(layout.Backup(transaction, reference.Client), reference.Name) })
            .Concat([layout.ObjectPath(record.Previous), layout.ObjectPath(record.Latest)]).Distinct(StringComparer.OrdinalIgnoreCase);
        if (paths.Count(path => Native.TryStat(path)?.Id == info.Id) != info.Links)
            throw new IOException("共享文件包含未识别的引用，请保留恢复数据。");
    }
    void CheckNames(Dictionary<string, (string? Id, string? Digest)>? backups = null, string? pending = null)
    {
        bool unregistered = false;
        foreach (string path in Directory.EnumerateFiles(Root))
            if (Path.GetExtension(path).ToLowerInvariant() is ".pending" or ".undo" && backups?.ContainsKey(path) != true)
            {
                if (path != pending) throw new IOException("发现未登记的补丁备份，已保留：" + path);
                unregistered = true;
            }
        if (unregistered)
            throw new IOException($"补丁日志未登记此临时备份，无法据此确认共享文件的写入状态。已停止恢复并保留文件：{pending}\n" +
                "请保留 Data\\transaction.json 和 Data\\patches 中的所有文件。确认归属后，仅将上述文件移到游戏和资源目录外另存，再点击「检查并更新」。无法确认时请保持原状。");
    }
    // An unfinished backup has a known file ID but no proof of its contents.
    static void PreservePending(string path, string id) =>
        Native.MovePrivateFile(path, path + $".{Guid.NewGuid():N}.kept", id, replace: false);
    void ClearFinished(Recovery state)
    {
        CheckNames(state.Backups);
        using var marker = Native.OpenForDeletion(Finished);
        Native.ConfirmPrivateFile(marker, Finished, state.HeaderId);
        using var log = File.Exists(Records) ? Native.OpenForDeletion(Records) : null;
        if ((log == null ? null : Native.Stamp(log).Fingerprint) != state.LogFingerprint)
            throw new IOException("清理前补丁日志发生变化。");
        string? logId = log == null ? null : Native.ConfirmPrivateFile(log, Records, null);
        // Keep the evidence until all recorded backups have been retired.
        foreach (var (path, (id, digest)) in state.Backups)
        {
            if (!File.Exists(path)) continue;
            if (digest == null)
            {
                PreservePending(path, id ?? throw new IOException("临时补丁备份缺少文件身份。"));
                continue;
            }
            using var file = new FileStream(Native.OpenForDeletion(path), FileAccess.Read);
            string actual = Native.ConfirmPrivateFile(file.SafeFileHandle, path, id);
            if (verifiedBackups.GetValueOrDefault(actual) != Native.Stamp(file.SafeFileHandle)
                && Convert.ToHexStringLower(SHA256.HashData(file)) != digest)
                throw new IOException("补丁备份内容发生变化，已保留：" + path);
            Native.DeleteName(path, actual, file.SafeFileHandle);
        }
        if (log != null) Native.DeleteName(Records, logId, log);
        Native.DeleteName(Finished, state.HeaderId, marker);
        verifiedBackups.Clear();
    }
    bool Owned(bool create) => new PoolMarker(PatchTool, 1, settings.GameId).Ensure(Root, ".hoyo-patches.json", create,
        "局部更新记录归属不匹配。", "局部更新目录包含无法识别的文件。");
    string Save(string transaction)
    {
        Owned(true);
        CheckNames();
        if (File.Exists(Journal) || File.Exists(Finished) || File.Exists(Records))
            throw new IOException("请先恢复上次局部更新。");
        var header = new Header(PatchTool, 2, settings.GameId, transaction);
        string payload = JsonSerializer.Serialize(header, Json.Options);
        var envelope = new Envelope(payload, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload))));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, Json.Options);
        if (bytes.Length > PatchJournal.MaximumBytes)
            throw new IOException("局部更新记录过大，已停止修改并保留恢复数据。");
        Json.WriteAtomic(Journal, open => open().Write(bytes), durable: true, publish: temp => File.Move(temp, Journal));
        return envelope.Digest;
    }
    public void ValidateJournal(string? transaction) => _ = Load(transaction);

    Recovery? Load(string? transaction)
    {
        if (!Owned(false)) return null;
        bool finished = File.Exists(Finished);
        if (!File.Exists(Journal) && !finished)
        {
            CheckNames();
            if (File.Exists(Records))
                throw new IOException("局部更新日志缺失，请保留恢复数据。");
            return null;
        }
        if (finished && File.Exists(Journal))
            throw new IOException("局部更新日志状态冲突，请保留恢复数据。");
        string path = finished ? Finished : Journal;
        using var input = File.OpenRead(path);
        string headerId = Native.ConfirmPrivateFile(input.SafeFileHandle, path, null);
        if (input.Length > PatchJournal.MaximumBytes)
            throw new IOException("局部更新记录过大。");
        var envelope = JsonSerializer.Deserialize<Envelope>(input, Json.Options) ?? throw new IOException("局部更新记录无法读取。");
        if (envelope.Payload == null || envelope.Digest != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(envelope.Payload))))
            throw new IOException("局部更新记录校验失败。");
        Header? header;
        try { header = JsonSerializer.Deserialize<Header>(envelope.Payload, Json.Options); }
        catch (JsonException error)
        { throw new IOException("补丁日志格式不支持，请保留备份并使用原版本恢复。", error); }
        if (header is not { Tool: PatchTool, Schema: 2 } || header.Game != settings.GameId
            || header.Transaction != transaction || !Guid.TryParseExact(header.Transaction, "N", out _))
            throw new IOException("局部更新记录与当前事务不匹配，请保留恢复文件。");
        var records = new List<Record>();
        var backups = new Dictionary<string, (string? Id, string? Digest)>(StringComparer.OrdinalIgnoreCase);
        var journal = new PatchJournal(Records, envelope.Digest);
        string? pendingId = null;
        foreach (var entry in journal.Read<JsonElement>())
        {
            if (entry.TryGetProperty("pending", out var pending))
            {
                pendingId = pending.GetString() ?? throw new IOException("临时补丁记录无效。");
                continue;
            }
            if (!entry.TryGetProperty("page", out var page))
            {
                var record = entry.Deserialize<Record>(Json.Options) ?? throw new IOException("局部更新记录为空。");
                backups.Add(Undo(header.Transaction, records.Count), (pendingId, record.UndoDigest));
                records.Add(record);
                pendingId = null;
                continue;
            }
            var part = page.Deserialize<PatchRange>(Json.Options);
            if (records.Count == 0 || part == null || part.Size is <= 0 or > BlockPipeline.PageSize || !Hashes.IsDigest(part.Md5))
                throw new IOException("局部更新写入记录无效。");
            records[^1].Pages[part.Offset] = part;
        }
        string temp = Pending(header.Transaction);
        if (pendingId != null) backups.Add(temp, (pendingId, null));
        else if (records.Count > 0 && File.Exists(temp))
        {
            string last = Undo(header.Transaction, records.Count - 1);
            if (!File.Exists(last)) backups.Add(temp, backups[last]);
        }
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (!Hashes.IsDigest(record.Previous) || !Hashes.IsDigest(record.Latest) || record.Previous == record.Latest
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
                if (range == null || range.Offset < end || range.Size <= 0 || range.Offset > record.Size - range.Size
                    || range.Md5 != null && !Hashes.IsDigest(range.Md5))
                    throw new IOException("局部更新恢复范围无效。");
                end = range.Offset + range.Size;
            }
        }
        CheckNames(backups, finished ? null : temp);
        return new(header.Transaction, records, finished, headerId, journal.ReadFingerprint, backups);
    }
    static string Digest(FileStream file)
    {
        file.Position = 0;
        return Convert.ToHexStringLower(MD5.HashData(file));
    }
    // Prove the entire old image without touching live bytes. Every differing part
    // must be a complete target chunk or a page logged before a streamed write.
    static bool NeedsRestore(FileStream live, FileStream undo, Record record, byte[] buffer)
    {
        string digest = Digest(live);
        if (digest == record.Previous) return false;
        if (undo.Name.EndsWith(".pending", StringComparison.OrdinalIgnoreCase))
            throw new IOException("补丁写入前共享文件已改变，已停止恢复。");
        if (digest == record.Latest) return true;
        using var original = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var current = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        live.Position = undo.Position = 0;
        void Unchanged(long end)
        {
            while (live.Position < end)
            {
                var bytes = buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - live.Position));
                live.ReadExactly(bytes);
                original.AppendData(bytes);
            }
        }
        foreach (var range in record.Ranges)
        {
            Unchanged(range.Offset);
            long end = range.Offset + range.Size;
            bool known = true;
            while (live.Position < end)
            {
                var page = record.Pages.GetValueOrDefault(live.Position);
                int count = (int)Math.Min(page?.Size ?? BlockPipeline.PageSize, end - live.Position);
                var data = buffer.AsMemory(0, count);
                var saved = buffer.AsSpan(count, count);
                live.ReadExactly(data.Span);
                undo.ReadExactly(saved);
                original.AppendData(saved);
                current.AppendData(data.Span);
                known &= data.Span.SequenceEqual(saved) || page?.Size == count && Hashes.DigestMemory(data) == page.Md5;
            }
            string actual = Convert.ToHexStringLower(current.GetHashAndReset());
            if (!known && actual != range.Md5) throw new IOException("补丁范围存在未知修改，已保留原文件和恢复数据。");
        }
        Unchanged(record.Size);
        if (Convert.ToHexStringLower(original.GetHashAndReset()) != record.Previous)
            throw new IOException("补丁范围外存在修改，已停止恢复。");
        return true;
    }
    public async Task<IReadOnlyList<PatchPlan>> Apply(IReadOnlyList<PatchPlan> plans, string transaction, Hashes hashes, IoScheduler io,
        Func<Entry, Chunk, Func<long, ReadOnlyMemory<byte>, CancellationToken, Task>, CancellationToken, Task> transfer,
        Action beforeWrite, Action<string> boundary, StageProgress progress, CancellationToken token)
    {
        if (plans.Count == 0)
            return [];
        var applied = new List<PatchPlan>();
        var journal = new PatchJournal(Records, Save(transaction));
        using var tracker = new UsnTracker();
        await using var prefetch = new PatchPrefetch(plans, io, transfer, token);
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            beforeWrite();
            string path = layout.ObjectPath(plan.Previous.Md5);
            long undoBytes = plan.UndoBytes;
            FileStream? owned = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
            var file = owned;
            try
            {
                var info = Native.Stat(file.SafeFileHandle);
                if (info.Id != plan.Identity || info.Links != plan.Links
                    || plan.References.Any(reference => Native.TryStat(ClientPath(reference))?.Id != info.Id)
                    || Path.Exists(layout.ObjectPath(plan.Latest.Md5)))
                    throw new IOException("共享文件在准备局部更新后发生变化，请重新检查。");
                if (info.Fingerprint != plan.Fingerprint)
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
                bool scan = fast || !trusted;
                string undoPath = Pending(transaction);
                string undoId;
                Record? record = null;
                using (var backup = new FileStream(undoPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous))
                {
                    undoId = Native.ConfirmPrivateFile(backup.SafeFileHandle, undoPath, null);
                    // The following durable record flushes this ownership entry before any live write.
                    journal.Append(new { Pending = undoId }, durable: false);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    using var original = trusted ? null : IncrementalHash.CreateHash(HashAlgorithmName.MD5);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(fast ? PatchPayloads.ScanBytes : BlockPipeline.PageSize);
                    long offset = 0;
                    int dirty = 0;
                    try
                    {
                        // When a full source check is necessary, capture undo during that
                        // same pass instead of reading the dirty regions a second time.
                        foreach (var range in scan ? [new PatchRange(0, plan.Previous.Size)] : plan.Ranges)
                        {
                            long position = range.Offset, end = range.Offset + range.Size;
                            while (position < end)
                            {
                                int wanted = (int)Math.Min(buffer.Length, end - position);
                                int count = await RandomAccess.ReadAsync(file.SafeFileHandle, buffer.AsMemory(0, wanted), position, token);
                                if (count == 0)
                                    throw new InvalidDataException("局部更新来源不完整。");
                                if (scan && OperationMetrics.Active.Value is { } sample)
                                    sample.HashBytes += count;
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
                                progress.Bytes(scan ? "校验并保存恢复数据 " + plan.Latest.Name : "保存恢复数据 " + plan.Latest.Name,
                                    scan ? position : offset, scan ? plan.Previous.Size : undoBytes);
                            }
                        }
                        if (original != null && Convert.ToHexStringLower(original.GetHashAndReset()) != plan.Previous.Md5)
                        {
                            file.Dispose();
                            // Refresh the actual content digest before normal rebuilding.
                            hashes.Matches(path, plan.Previous, true, token);
                        }
                        else
                        {
                            if (targetHash != null)
                            {
                                targetDigest = Convert.ToHexStringLower(targetHash.GetHashAndReset());
                                if (targetDigest != plan.Latest.Md5)
                                    throw new InvalidDataException("局部更新文件校验失败。");
                            }
                            OperationMetrics.Flush(backup);
                            string digest = Convert.ToHexStringLower(hash.GetHashAndReset());
                            var ranges = payloads?.RecoveryRanges() ?? plan.Changes.Select(chunk => new PatchRange(chunk.Offset, chunk.Size, chunk.Md5)).ToArray();
                            record = new(plan.Previous.Md5, plan.Latest.Md5, plan.Latest.Size, plan.Identity, plan.References, ranges, digest);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                    // Keep the pending payload exclusive until its journal record is durable.
                    if (record != null)
                    {
                        if (OperationMetrics.Active.Value is { } metrics) metrics.UndoBytes += undoBytes;
                        boundary("patch-pending");
                        journal.Append(record);
                        boundary("patch-recorded");
                    }
                }
                if (record == null)
                {
                    PreservePending(undoPath, undoId);
                    continue;
                }
                string undo = Undo(transaction, applied.Count);
                Native.MovePrivateFile(undoPath, undo, undoId, replace: false);
                using (var guard = File.OpenRead(undo))
                {
                    Native.ConfirmPrivateFile(guard.SafeFileHandle, undo, undoId);
                    verifiedBackups[undoId] = Native.Stamp(guard.SafeFileHandle);
                    boundary("patch-backed-up");
                    long written = 0;
                    async Task Write(Chunk chunk, long offset, ReadOnlyMemory<byte> bytes, CancellationToken ct)
                    {
                        ct.ThrowIfCancellationRequested();
                        beforeWrite();
                        var current = Native.Stat(file.SafeFileHandle);
                        if (offset < 0 || offset > chunk.Size - bytes.Length || current.Links != plan.Links)
                            throw new IOException("局部更新写入范围或共享引用发生变化。");
                        KnownLinks(record, current, transaction);
                        // A streamed transfer can stop before the manifest chunk is complete.
                        if (bytes.Length != chunk.Size)
                            journal.Append(new { Page = new PatchRange(chunk.Offset + offset, bytes.Length, Hashes.DigestMemory(bytes)) });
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
                            using var lease = await io.Reserve(ChunkResolver.BufferedBytes(chunk), token);
                            await transfer(plan.Latest, chunk, (offset, bytes, ct) => Write(chunk, offset, bytes, ct), token);
                        }
                    OperationMetrics.Flush(file);
                    boundary("patch-flushed");
                }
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
        if (state == null) return;
        beforeWrite();
        var protectedFiles = new List<FileStream>();
        var rollback = new List<(FileStream File, FileStream Backup, bool Restore)>();
        // Verification needs two pages. Once the group passes, reuse the same buffer for rollback.
        bool verifyOnly = committed || state.Finished;
        byte[] buffer = verifyOnly || state.Records.Count == 0 ? [] : ArrayPool<byte>.Shared.Rent(PatchPayloads.ScanBytes);
        try
        {
            // Verify every undo payload and file identity before restoring any bytes.
            foreach (var (index, record) in state.Records.Index())
            {
                string path = layout.ObjectPath(record.Previous), next = layout.ObjectPath(record.Latest);
                var info = Native.TryStat(path);
                if (info == null && !committed || info != null && (info.Id != record.Identity || info.Length != record.Size))
                    throw new IOException("待恢复的共享文件身份发生变化，请保留恢复数据。");
                if (info != null)
                    KnownLinks(record, info, state.Transaction);
                if (state.Finished && (committed ? info != null : Native.TryStamp(next, confirmPath: true) != null))
                    throw new IOException("补丁完成标记与共享文件状态不符，请保留恢复数据。");
                if (committed && verifiedFiles.TryGetValue(record.Identity, out var pin))
                {
                    if (!pin.HasLinks(record.References.Select(ClientPath).Append(next).ToArray()))
                        throw new IOException("共享更新目标在提交期间发生变化。");
                    KnownLinks(record, Native.Stat(next), state.Transaction);
                    continue;
                }

                // After commit the old pool name may already have been retired.
                string source = committed && Native.TryStamp(next, confirmPath: true) != null ? next : path;
                var file = verifyOnly
                    ? new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.Asynchronous)
                    : new FileStream(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.RandomAccess);
                protectedFiles.Add(file);
                Native.ConfirmPath(file.SafeFileHandle, source);
                var current = Native.Stat(file.SafeFileHandle);
                if (current.Id != record.Identity || current.Length != record.Size)
                    throw new IOException("恢复前共享文件身份发生变化。");
                KnownLinks(record, current, state.Transaction);
                if (verifyOnly)
                {
                    if (record.References.Any(r => Native.TryStamp(ClientPath(r), confirmPath: true)?.Id != record.Identity)
                        || Digest(file) != (committed ? record.Latest : record.Previous))
                        throw new IOException("共享文件与事务结果不符，请保留恢复数据。");
                    continue;
                }

                string undo = Undo(state.Transaction, index);
                if (index == state.Records.Count - 1 && !File.Exists(undo))
                    undo = Pending(state.Transaction);
                var backup = new FileStream(undo, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
                protectedFiles.Add(backup);
                string backupId = Native.ConfirmPrivateFile(backup.SafeFileHandle, undo, state.Backups[undo].Id);
                if (backup.Length != record.Ranges.Sum(range => range.Size)
                    || Convert.ToHexStringLower(SHA256.HashData(backup)) != record.UndoDigest)
                    throw new IOException("局部更新恢复数据校验失败，请保留现有文件。");
                verifiedBackups[backupId] = Native.Stamp(backup.SafeFileHandle);
                if (File.Exists(next) && Native.Stat(next).Id != record.Identity)
                    throw new IOException("共享更新目标被其他文件占用，请保留恢复数据。");
                rollback.Add((file, backup, NeedsRestore(file, backup, record, buffer)));
            }
            if (state.Finished) { ClearFinished(state); return; }
            for (int index = state.Records.Count - 1; index >= 0; index--)
            {
                var record = state.Records[index];
                beforeWrite();
                string path = layout.ObjectPath(record.Previous), next = layout.ObjectPath(record.Latest);
                if (!committed)
                {
                    var (file, backup, restore) = rollback[index];
                    if (restore)
                    {
                        KnownLinks(record, Native.Stat(file.SafeFileHandle), state.Transaction);
                        backup.Position = 0;
                        foreach (var range in record.Ranges)
                        {
                            file.Position = range.Offset;
                            long end = range.Offset + range.Size;
                            while (file.Position < end)
                            {
                                var bytes = buffer.AsSpan(0, (int)Math.Min(buffer.Length, end - file.Position));
                                backup.ReadExactly(bytes);
                                file.Write(bytes);
                            }
                        }
                        OperationMetrics.Flush(file);
                        if (Digest(file) != record.Previous)
                            throw new IOException("恢复后的共享文件校验失败，请保留恢复数据。");
                    }
                    boundary?.Invoke("patch-restored");
                    file.Dispose();
                    if (File.Exists(next))
                        Native.DeleteName(next, record.Identity);
                }
                else if (File.Exists(path))
                {
                    var info = Native.Stat(path);
                    if (info.Id != record.Identity)
                        throw new IOException("共享文件在提交期间发生变化。");
                    KnownLinks(record, info, state.Transaction);
                    if (verifiedFiles.TryGetValue(record.Identity, out var pin))
                        verifiedFiles[record.Identity] = pin.RetirePatch(next);
                    else
                    {
                        Native.LinkVerified(path, next, record.Identity, replace: false);
                        Native.DeleteName(path, record.Identity);
                    }
                    boundary?.Invoke("patch-retired");
                }
            }
            // A durable completion marker distinguishes interrupted cleanup from a lost header.
            Native.MovePrivateFile(Journal, Finished, state.HeaderId, replace: false);
            boundary?.Invoke("patch-journal-cleared");
        }
        finally
        {
            if (buffer.Length != 0) ArrayPool<byte>.Shared.Return(buffer);
            foreach (var file in protectedFiles) file.Dispose();
            Dispose();
        }
        ClearFinished(state);
    }
    public void Dispose() { foreach (var pin in verifiedFiles.Values) pin.Dispose(); verifiedFiles.Clear(); }
}
