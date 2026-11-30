using System.Buffers.Binary;

namespace ResponsivenessManager.Core.ResourceMonitor;

internal enum GpuResourceKind
{
    Unclassified,
    Buffer,
    Texture2D,
    D3d12Buffer,
    D3d12Texture2D,
    Mixed
}

internal readonly record struct GpuMappingBytes(GpuResourceKind Kind, ulong Bytes);

/// <summary>Tracks observed UMD mappings. The result is partial and is not physical residency.</summary>
internal sealed class GpuResourceMappings
{
    private const int DefaultLimit = 65536;
    private readonly int limit;
    private readonly Dictionary<Mapping, int> mappings = [];
    private readonly Dictionary<ulong, Resource> resources = [];

    private readonly record struct Mapping(ulong Resource, ulong Allocation, ulong Offset, ulong Size, uint Flags, uint Semantic);
    private readonly record struct Resource(int Generation, GpuResourceKind Kind);
    private readonly record struct Edge(ulong Offset, GpuResourceKind Kind, int Delta);

    public GpuResourceMappings(int limit = DefaultLimit)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        this.limit = limit;
    }

    public bool Incomplete { get; private set; }

    public void ObserveMapping(int eventId, int version, ReadOnlySpan<byte> payload)
    {
        if (eventId is not (1 or 2 or 3)) return;
        if (version != 0 || payload.Length != 40)
        {
            Incomplete = true;
            return;
        }

        var mapping = new Mapping(
            BinaryPrimitives.ReadUInt64LittleEndian(payload),
            BinaryPrimitives.ReadUInt64LittleEndian(payload[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(payload[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(payload[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(payload[36..]));
        if (mapping.Allocation == 0 || mapping.Size == 0 || mapping.Offset > ulong.MaxValue - mapping.Size)
        {
            Incomplete = true;
            return;
        }

        if (eventId == 3)
        {
            if (!mappings.Remove(mapping)) Incomplete = true;
            return;
        }
        if (mappings.ContainsKey(mapping))
        {
            Incomplete = true;
            return;
        }
        if (mappings.Count >= limit)
        {
            Incomplete = true;
            return;
        }
        mappings.Add(mapping, resources.GetValueOrDefault(mapping.Resource).Generation);
    }

    public void ObserveResource(ulong handle, GpuResourceKind kind, bool stopped, bool rundown = false)
    {
        if (handle == 0 || kind is not (GpuResourceKind.Buffer or GpuResourceKind.Texture2D or
            GpuResourceKind.D3d12Buffer or GpuResourceKind.D3d12Texture2D))
        {
            Incomplete = true;
            return;
        }
        if (!resources.TryGetValue(handle, out var previous) && resources.Count >= limit)
        {
            Incomplete = true;
            return;
        }
        if (stopped)
        {
            if (previous.Kind != kind) Incomplete = true;
            resources[handle] = new(previous.Generation + 1, GpuResourceKind.Unclassified);
        }
        else if (previous.Kind is not GpuResourceKind.Unclassified && (!rundown || previous.Kind != kind))
        {
            Incomplete = true;
            resources[handle] = new(previous.Generation + 1, kind);
        }
        else
        {
            resources[handle] = new(previous.Generation, kind);
        }
    }

    public void MarkIncomplete() => Incomplete = true;

    public void ExcludeResource(ulong handle)
    {
        if (resources.TryGetValue(handle, out var resource))
            resources[handle] = new(resource.Generation + 1, GpuResourceKind.Unclassified);
    }

    public void ExcludeD3d12Resources()
    {
        foreach (var (handle, resource) in resources.ToArray())
            if (resource.Kind is GpuResourceKind.D3d12Buffer or GpuResourceKind.D3d12Texture2D)
                resources[handle] = new(resource.Generation + 1, GpuResourceKind.Unclassified);
    }

    public IReadOnlyList<GpuMappingBytes> Summarize()
    {
        var totals = new ulong[(int)GpuResourceKind.Mixed + 1];
        foreach (var group in mappings.GroupBy(pair => pair.Key.Allocation))
        {
            var edges = new List<Edge>();
            foreach (var (mapping, generation) in group)
            {
                var resource = resources.GetValueOrDefault(mapping.Resource);
                var kind = mapping.Semantic == 0 && generation == resource.Generation
                    ? resource.Kind : GpuResourceKind.Unclassified;
                edges.Add(new(mapping.Offset, kind, 1));
                edges.Add(new(mapping.Offset + mapping.Size, kind, -1));
            }
            edges.Sort((left, right) => left.Offset.CompareTo(right.Offset));
            var active = new int[(int)GpuResourceKind.Mixed];
            var previousOffset = edges[0].Offset;
            foreach (var edge in edges)
            {
                if (edge.Offset > previousOffset)
                {
                    var activeKinds = 0;
                    var kind = GpuResourceKind.Unclassified;
                    for (var index = 0; index < active.Length; index++)
                        if (active[index] > 0) { activeKinds++; kind = (GpuResourceKind)index; }
                    if (activeKinds > 0)
                    {
                        if (activeKinds > 1) kind = GpuResourceKind.Mixed;
                        var length = edge.Offset - previousOffset;
                        if (totals[(int)kind] > ulong.MaxValue - length)
                        {
                            Incomplete = true;
                            return [];
                        }
                        totals[(int)kind] += length;
                    }
                }
                active[(int)edge.Kind] += edge.Delta;
                previousOffset = edge.Offset;
            }
        }
        return Enumerable.Range(0, totals.Length)
            .Where(index => totals[index] != 0)
            .Select(index => new GpuMappingBytes((GpuResourceKind)index, totals[index])).ToArray();
    }
}
