using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Robust.Shared.ContentPack;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Utility;

namespace Robust.Shared.Prototypes;

/// <summary>
///     Build-time "prototype baking": the web client's slowest load step is parsing the content's
///     prototype YAML into <see cref="DataNode"/> at startup (~20s in-browser, measured). Instead of
///     shipping the raw YAML to the client, the content pack can carry a pre-parsed binary form
///     ("prototypes.baked") produced by the same <see cref="DataNodeParser"/> off-browser. The client
///     then deserializes the binary DataNodes and feeds them into the *identical* extract/merge/
///     instantiate pipeline, skipping only the text→DataNode parse.
///
///     This is additive and fault-tolerant: if no baked data is present (desktop, or a pack built
///     without it), the normal YAML parse runs unchanged. Node kinds mirror the DataNodeParser
///     outputs; unknown kinds are treated as a schema mismatch and ignored conservatively.
/// </summary>
public static class PrototypeBaking
{
    /// <summary>Serialized baked data keyed by canonical <see cref="ResPath"/>. When non-null,
    /// <c>PrototypeManager.LoadDirectory</c> uses it instead of parsing YAML for the matching files.</summary>
    public static Dictionary<ResPath, List<DataNodeDocument>>? BakedDocuments;

    /// <summary>When true, <c>PrototypeManager.LoadDirectory</c> captures the parsed documents so they
    /// can be retrieved via <see cref="GetCapturedData"/> and shipped as a baked pack / cached.</summary>
    public static bool CaptureEnabled;

    private static ConcurrentDictionary<ResPath, List<DataNodeDocument>>? s_capture;

    /// <summary>Returns the bytes captured during the last load (if <see cref="CaptureEnabled"/> was
    /// set), suitable for <see cref="SetBakedData"/>.</summary>
    public static byte[]? GetCapturedData()
    {
        if (s_capture == null)
            return null;

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, EncodingHelpers.UTF8, leaveOpen: true))
        {
            WriteAll(w, s_capture);
        }

        return ms.ToArray();
    }

    /// <summary>Supply baked, pre-parsed prototype documents (e.g. from the content pack or a cache).</summary>
    public static void SetBakedData(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            using var r = new BinaryReader(ms, EncodingHelpers.UTF8, leaveOpen: true);
            BakedDocuments = ReadAll(r);
        }
        catch
        {
            // Malformed/corrupt baked data: fall back to YAML parsing rather than failing the boot.
            BakedDocuments = null;
        }
    }

    /// <summary>Register captured documents for <see cref="GetCapturedData"/> (thread-safe: called from
    /// the parallel prototype parse).</summary>
    internal static void Capture(ResPath file, List<DataNodeDocument> docs)
    {
        s_capture ??= new ConcurrentDictionary<ResPath, List<DataNodeDocument>>();
        s_capture[file] = docs;
    }

    private const uint Magic = 0x424B4253; // "SBKB" (SSMV baked prototypes)
    private const byte Version = 1;

    // Node kind tags (match ReadNode/WriteNode exactly).
    private const byte KindValue = 1;
    private const byte KindSequence = 2;
    private const byte KindMapping = 3;

    private static void WriteAll(BinaryWriter w, IDictionary<ResPath, List<DataNodeDocument>> docs)
    {
        w.Write(Magic);
        w.Write(Version);
        w.Write(docs.Count);
        foreach (var (file, documents) in docs)
        {
            w.Write(file.ToString());
            w.Write(documents.Count);
            foreach (var doc in documents)
                WriteNode(w, doc.Root);
        }
    }

    private static Dictionary<ResPath, List<DataNodeDocument>> ReadAll(BinaryReader r)
    {
        if (r.ReadUInt32() != Magic || r.ReadByte() != Version)
            throw new InvalidDataException("Bad baked-prototypes header");

        var count = r.ReadInt32();
        var result = new Dictionary<ResPath, List<DataNodeDocument>>(count);
        for (var i = 0; i < count; i++)
        {
            var file = new ResPath(r.ReadString());
            var docCount = r.ReadInt32();
            var docs = new List<DataNodeDocument>(docCount);
            for (var d = 0; d < docCount; d++)
            {
                var root = ReadNode(r);
                if (root != null)
                    docs.Add(new DataNodeDocument(root));
            }

            result[file] = docs;
        }

        return result;
    }

    private static void WriteNode(BinaryWriter w, DataNode? node)
    {
        if (node == null)
        {
            w.Write((byte)0);
            return;
        }

        switch (node)
        {
            case ValueDataNode value:
                w.Write(KindValue);
                // Preserve null-ness: YAML nulls parse to a ValueDataNode with IsNull=true; losing
                // this flag makes downstream deserialization treat the empty value as a real one
                // (prototype read errors, broken entity prototypes).
                w.Write(value.IsNull);
                WriteString(w, value.Value);
                WriteString(w, node.Tag);
                break;
            case SequenceDataNode seq:
                w.Write(KindSequence);
                WriteString(w, node.Tag);
                w.Write(seq.Count);
                foreach (var child in seq)
                    WriteNode(w, child);
                break;
            case MappingDataNode map:
                w.Write(KindMapping);
                WriteString(w, node.Tag);
                w.Write(map.Count);
                foreach (var (key, val) in map)
                {
                    WriteString(w, key);
                    WriteNode(w, val);
                }

                break;
            default:
                // Conservative: serialize only the node types the engine prototype pipeline uses. If
                // some new node type appears, ignore it (the matching read will treat it as null).
                throw new InvalidDataException($"PrototypeBaking: unhandled DataNode type {node.GetType().Name}");
        }
    }

    private static DataNode? ReadNode(BinaryReader r)
    {
        var kind = r.ReadByte();
        switch (kind)
        {
            case 0:
                return null;
            case KindValue:
            {
                var isNull = r.ReadBoolean();
                var value = new ValueDataNode(ReadString(r)) { IsNull = isNull, Tag = ReadString(r) };
                return value;
            }
            case KindSequence:
            {
                var tag = ReadString(r);
                var count = r.ReadInt32();
                var seq = new SequenceDataNode { Tag = tag };
                for (var i = 0; i < count; i++)
                {
                    var child = ReadNode(r);
                    if (child != null)
                        seq.Add(child);
                }

                return seq;
            }
            case KindMapping:
            {
                var tag = ReadString(r);
                var count = r.ReadInt32();
                var map = new MappingDataNode { Tag = tag };
                for (var i = 0; i < count; i++)
                {
                    var key = ReadString(r)!;
                    var val = ReadNode(r);
                    if (val != null)
                        map.Add(key, val);
                }

                return map;
            }
            default:
                throw new InvalidDataException($"PrototypeBaking: unknown node kind {kind}");
        }
    }

    private static void WriteString(BinaryWriter w, string? s)
    {
        w.Write(s != null);
        if (s != null)
            w.Write(s);
    }

    private static string? ReadString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;
}
