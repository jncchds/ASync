using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ASync.Client.Core.Sync;

/// <summary>
/// The new files the last run would have sent next (<c>next-uploads.json</c> in the folder's state directory): the next run hands them to
/// the phone's system at once, before it lists the storage and compares, so that a wake-up of a few seconds already keeps uploads going.
/// Every run writes it anew while it uploads. It is only a hint: a file is offered while it is still the same on this device and not known
/// to be stored, and the server never replaces a file with such an upload.
/// </summary>
public sealed class NextUploads
{
    /// <summary>Several times what the system takes at once, so that it lasts for a few wake-ups without a run that gets through.</summary>
    public const int Most = 1000;
    private const string FileName = "next-uploads.json";
    private const int SaveEvery = 20;

    private readonly string _file;
    private List<OfferedUpload> _files;
    private int _unsaved;

    private NextUploads(string file, List<OfferedUpload> files) => (_file, _files) = (file, files);

    public IReadOnlyList<OfferedUpload> Files => _files;

    public static NextUploads Load(string stateDirectory)
    {
        var file = Path.Combine(stateDirectory, FileName);
        List<OfferedUpload>? files = null;
        try { if (File.Exists(file)) files = JsonSerializer.Deserialize(File.ReadAllBytes(file), NextUploadsJson.Default.ListOfferedUpload); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new NextUploads(file, files?.Where(f => f?.Path is not null).ToList() ?? []);
    }

    /// <summary>What is next now, in order; written at once.</summary>
    public void Set(IEnumerable<OfferedUpload> files)
    {
        List<OfferedUpload> next = [.. files.Take(Most)];
        if (next.SequenceEqual(_files)) return;
        _files = next;
        _unsaved = SaveEvery;
        Save();
    }

    /// <summary>The run sent it itself. Written after a few, and by <see cref="Save"/>.</summary>
    public void Sent(string path)
    {
        if (_files.RemoveAll(f => f.Path == path) > 0 && ++_unsaved >= SaveEvery) Save();
    }

    /// <summary>
    /// Offers the files to the system. What it took leaves the list; what it did not take although there was room (a photo only in iCloud)
    /// goes to its end, so that it does not hold up the others every time.
    /// </summary>
    /// <param name="local">The file as it is on this device now; null: not there, or not part of the folder any more.</param>
    /// <returns>How many the system took.</returns>
    public async Task<int> OfferAsync(IUploadHandOff handOff, Func<string, (long Size, long Modified)?> local, Func<string, bool> stored,
        Func<string, Stream> open, RunProgress? progress, CancellationToken ct)
    {
        if (_files.Count == 0) return 0;
        var has = handOff.Current.Select(h => h.Path).ToHashSet(StringComparer.Ordinal);
        List<OfferedUpload> offer = [.. _files.Where(f => !has.Contains(f.Path) && !stored(f.Path) && local(f.Path) == (f.Size, f.Modified))];
        HashSet<string> taken = [];
        if (offer.Count > 0)
        {
            var opened = new ConcurrentQueue<string>();
            Stream Open(string path)
            {
                opened.Enqueue(path);
                return open(path);
            }
            try { taken = (await handOff.OfferAsync(offer, Open, ct)).Except(handOff.Waiting).ToHashSet(StringComparer.Ordinal); }
            catch (OperationCanceledException)
            {
                var had = Interrupted(handOff, offer, opened); // not in the call below: without a progress it would not run
                progress?.HandedOver(had);
                throw;
            }
        }
        progress?.HandedOver(taken.Count);
        var left = offer.Where(f => !taken.Contains(f.Path)).ToList();
        if (handOff.HasRoom && taken.Count > 0)
        {
            var last = offer.FindLastIndex(f => taken.Contains(f.Path));
            var passed = offer.Take(last).Where(f => !taken.Contains(f.Path)).ToList();
            left = [.. left.Except(passed), .. passed];
        }
        Set(left);
        return taken.Count;
    }

    /// <summary>
    /// The run was stopped while it offered <paramref name="offer"/>: the files it had opened and not
    /// handed over go to the end. One that takes longer than the phone's half minute in the background (a video that iCloud has to send
    /// first) would otherwise stop every run at the same place.
    /// </summary>
    /// <returns>How many the system had taken by then.</returns>
    public int Interrupted(IUploadHandOff handOff, IReadOnlyList<OfferedUpload> offer, IReadOnlyCollection<string> opened)
    {
        var has = handOff.Current.Select(h => h.Path).ToHashSet(StringComparer.Ordinal);
        var left = offer.Where(f => !has.Contains(f.Path)).ToList();
        var read = opened.ToHashSet(StringComparer.Ordinal);
        var last = left.Where(f => read.Contains(f.Path)).ToList();
        Set([.. left.Except(last).Take(Most - last.Count), .. last]);
        return offer.Count - left.Count;
    }

    public void Save()
    {
        if (_unsaved == 0) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_files, NextUploadsJson.Default.ListOfferedUpload));
            File.Move(temp, _file, overwrite: true);
            _unsaved = 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // a hint: the run goes on without it
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(List<OfferedUpload>))]
internal partial class NextUploadsJson : JsonSerializerContext;
