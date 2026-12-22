using System;
using System.Collections.Generic;
using NE.ChatAI.Chats;

namespace NE.ChatAI.Scenarios;

internal sealed partial class ScenarioRunScope
{
    public bool SkipIfReplacementSliceEmpty(UINodeRunContext context)
    {
        if (!TargetsOnlyEmptyReplacement(context.NodeId))
            return false;

        MarkSkipped(context.NodeId);
        context.Log("Skipped: replacement slice has no messages.");
        return true;
    }

    private bool TargetsOnlyEmptyReplacement(string modelNodeId)
    {
        HashSet<string> visited = [with(StringComparer.Ordinal), modelNodeId];
        Queue<string> pending = new();
        pending.Enqueue(modelNodeId);
        var sawReplace = false;

        while (pending.Count > 0)
        {
            var currentId = pending.Dequeue();

            for (var i = 0; i < Document.Edges.Length; i++)
            {
                UINodeEdge edge = Document.Edges[i];

                if (!string.Equals(edge.FromNode, currentId, StringComparison.Ordinal))
                    continue;

                UINode? target = ScenarioDependencies.FindEnabledNode(Document, edge.ToNode);

                if (target is null)
                    continue;

                if (string.Equals(target.Type, InsertRecordNode.NodeKey, StringComparison.Ordinal)
                    || string.Equals(target.Type, WriteDraftNode.NodeKey, StringComparison.Ordinal)
                    || string.Equals(target.Type, SetVisualNode.NodeKey, StringComparison.Ordinal))
                {
                    return false;
                }

                if (string.Equals(target.Type, ReplaceRecordNode.NodeKey, StringComparison.Ordinal))
                {
                    sawReplace = true;

                    if (!HasEmptyWiredSlice(target.Id))
                        return false;
                }

                if (visited.Add(target.Id))
                    pending.Enqueue(target.Id);
            }
        }

        return sawReplace;
    }

    private bool HasEmptyWiredSlice(string writerNodeId)
    {
        UINodeNetwork? network = null;

        lock (_sync)
        {
            var hasWiredSlice = false;

            for (var i = 0; i < Document.Edges.Length; i++)
            {
                UINodeEdge edge = Document.Edges[i];

                if (!string.Equals(edge.ToNode, writerNodeId, StringComparison.Ordinal)
                    || !string.Equals(edge.ToPin, nameof(ReplaceRecordNode.Slice), StringComparison.Ordinal))
                {
                    continue;
                }

                hasWiredSlice = true;

                if (_slicesByNode.TryGetValue(edge.FromNode, out MessageSlice? slice))
                {
                    if (slice.FirstMessageId is not null)
                        return false;

                    continue;
                }

                network ??= _network ??= ScenarioCatalog.Resolve(this).Materialize(Document);

                if (!IsUninitializedMessagesNodeEmpty(network, edge.FromNode))
                    return false;
            }

            return hasWiredSlice;
        }
    }

    private bool IsUninitializedMessagesNodeEmpty(UINodeNetwork network, string nodeId)
    {
        for (var i = 0; i < network.Nodes.Length; i++)
        {
            if (string.Equals(network.Nodes[i].Id, nodeId, StringComparison.Ordinal) && network.Nodes[i].Node is MessagesNode messages)
            {
                (IReadOnlySet<string>? overwrittenTags, var beforeAnchorId) = ResolveOverwrittenReplacementsCore(network);
                return ChatRecords.Slice(Chat.Messages, Chat.Records, messages.SkipStart, messages.SkipEnd, messages.Last, messages.Raw, overwrittenTags, beforeAnchorId).FirstMessageId is null;
            }
        }

        return false;
    }

    private (IReadOnlySet<string>? Tags, string? AnchorId) ResolveOverwrittenReplacementsCore(UINodeNetwork network)
    {
        if (Chat.Messages.Count == 0)
            return (null, null);

        HashSet<string>? tags = null;

        for (var i = 0; i < network.Nodes.Length; i++)
        {
            UINodeInstance instance = network.Nodes[i];

            if (instance.Node is ReplaceRecordNode && ResolveWriterTag(network, instance) is string tag)
            {
                tags ??= [with(StringComparer.Ordinal)];
                _ = tags.Add(tag);
            }
        }

        return tags is null ? (null, null) : (tags, Chat.Messages[^1].Id);
    }

    private static string? ResolveWriterTag(UINodeNetwork network, UINodeInstance instance)
    {
        string? direct;

        if (instance.Node is InsertRecordNode insert)
            direct = insert.Tag;
        else if (instance.Node is ReplaceRecordNode replace)
            direct = replace.Tag;
        else
            return null;

        for (var i = 0; i < network.Connections.Length; i++)
        {
            UINodeConnection connection = network.Connections[i];

            if (string.Equals(connection.To.Id, instance.Id, StringComparison.Ordinal)
                && string.Equals(connection.ToPin, nameof(InsertRecordNode.Tag), StringComparison.Ordinal))
            {
                return connection.From.Node is TextNode textNode && !string.IsNullOrWhiteSpace(textNode.Value)
                    ? textNode.Value.Trim()
                    : null;
            }
        }

        return string.IsNullOrWhiteSpace(direct) ? null : direct.Trim();
    }

    public (DraftWriteMode? Mode, bool Direct) ResolveDraftTarget(string modelNodeId)
    {
        for (var i = 0; i < Document.Edges.Length; i++)
        {
            UINodeEdge edge = Document.Edges[i];

            if (string.Equals(edge.FromNode, modelNodeId, StringComparison.Ordinal)
                && string.Equals(edge.FromPin, nameof(ModelCallNode.Text), StringComparison.Ordinal)
                && string.Equals(edge.ToPin, nameof(WriteDraftNode.Text), StringComparison.Ordinal)
                && ScenarioDependencies.FindEnabledNode(Document, edge.ToNode) is UINode directTarget
                && string.Equals(directTarget.Type, WriteDraftNode.NodeKey, StringComparison.Ordinal))
            {
                return (ReadDraftWriteMode(directTarget), true);
            }
        }

        HashSet<string> visited = [with(StringComparer.Ordinal), modelNodeId];
        Queue<string> pending = new();
        pending.Enqueue(modelNodeId);

        while (pending.Count > 0)
        {
            var currentId = pending.Dequeue();

            for (var i = 0; i < Document.Edges.Length; i++)
            {
                UINodeEdge edge = Document.Edges[i];

                if (!string.Equals(edge.FromNode, currentId, StringComparison.Ordinal))
                    continue;

                UINode? target = ScenarioDependencies.FindEnabledNode(Document, edge.ToNode);

                if (target is null)
                    continue;

                if (string.Equals(target.Type, WriteDraftNode.NodeKey, StringComparison.Ordinal))
                    return (ReadDraftWriteMode(target), false);

                if (visited.Add(target.Id))
                    pending.Enqueue(target.Id);
            }
        }

        return (null, false);
    }

    public bool HasDirectModelInput(string writerNodeId)
    {
        for (var i = 0; i < Document.Edges.Length; i++)
        {
            UINodeEdge edge = Document.Edges[i];

            if (string.Equals(edge.ToNode, writerNodeId, StringComparison.Ordinal)
                && string.Equals(edge.ToPin, nameof(WriteDraftNode.Text), StringComparison.Ordinal)
                && string.Equals(edge.FromPin, nameof(ModelCallNode.Text), StringComparison.Ordinal)
                && ScenarioDependencies.FindEnabledNode(Document, edge.FromNode) is UINode source
                && string.Equals(source.Type, ModelCallNode.NodeKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static DraftWriteMode ReadDraftWriteMode(UINode node)
        => ScenarioDependencies.ReadEnum(node, nameof(WriteDraftNode.Mode), DraftWriteMode.Replace);

    public string? ResolveStreamingAnchor(string modelNodeId)
    {
        if (Chat.Messages.Count == 0)
            return null;

        HashSet<string> visited = [with(StringComparer.Ordinal), modelNodeId];
        Queue<string> pending = new();
        pending.Enqueue(modelNodeId);

        while (pending.Count > 0)
        {
            var currentId = pending.Dequeue();

            for (var i = 0; i < Document.Edges.Length; i++)
            {
                UINodeEdge edge = Document.Edges[i];

                if (!string.Equals(edge.FromNode, currentId, StringComparison.Ordinal))
                    continue;

                UINode? target = ScenarioDependencies.FindEnabledNode(Document, edge.ToNode);

                if (target is null)
                    continue;

                if (string.Equals(target.Type, ReplaceRecordNode.NodeKey, StringComparison.Ordinal) || string.Equals(target.Type, InsertRecordNode.NodeKey, StringComparison.Ordinal))
                {
                    if (string.Equals(target.Type, InsertRecordNode.NodeKey, StringComparison.Ordinal) && ScenarioDependencies.ReadBool(target, nameof(InsertRecordNode.Clear)))
                        continue;

                    if (string.Equals(target.Type, InsertRecordNode.NodeKey, StringComparison.Ordinal) && FindSliceAnchorForWriter(target.Id) is string sliceEnd)
                        return sliceEnd;

                    return Chat.Messages[^1].Id;
                }

                if (visited.Add(target.Id))
                    pending.Enqueue(target.Id);
            }
        }

        return null;
    }

    private string? FindSliceAnchorForWriter(string writerNodeId)
    {
        lock (_sync)
        {
            for (var i = 0; i < Document.Edges.Length; i++)
            {
                UINodeEdge edge = Document.Edges[i];

                if (string.Equals(edge.ToNode, writerNodeId, StringComparison.Ordinal)
                    && string.Equals(edge.ToPin, nameof(ReplaceRecordNode.Slice), StringComparison.Ordinal)
                    && _slicesByNode.TryGetValue(edge.FromNode, out MessageSlice? slice)
                    && slice.LastMessageId is string lastId)
                {
                    return lastId;
                }
            }
        }

        return null;
    }

    public (IReadOnlySet<string>? Tags, string? AnchorId) ResolveOverwrittenReplacements()
    {
        if (Chat.Messages.Count == 0)
            return (null, null);

        UINodeNetwork network;

        lock (_sync)
            network = _network ??= ScenarioCatalog.Resolve(this).Materialize(Document);

        return ResolveOverwrittenReplacementsCore(network);
    }

    public string? ResolveOverwrittenAnchor(string? tag)
    {
        if (Chat.Messages.Count == 0 || string.IsNullOrWhiteSpace(tag))
            return null;

        var trimmed = tag.Trim();
        UINodeNetwork network;

        lock (_sync)
            network = _network ??= ScenarioCatalog.Resolve(this).Materialize(Document);

        string? earliestAnchorId = null;
        var earliestIndex = int.MaxValue;

        for (var i = 0; i < network.Nodes.Length; i++)
        {
            UINodeInstance instance = network.Nodes[i];
            var writerTag = ResolveWriterTag(network, instance);

            if (!string.Equals(writerTag, trimmed, StringComparison.Ordinal))
                continue;

            var anchorId = ResolveWriterAnchor(network, instance);

            if (anchorId is null)
                continue;

            var index = ChatEditing.IndexOf(Chat.Messages, anchorId);

            if (index >= 0 && index < earliestIndex)
            {
                earliestIndex = index;
                earliestAnchorId = anchorId;
            }
        }

        return earliestAnchorId;
    }

    private string? ResolveWriterAnchor(UINodeNetwork network, UINodeInstance writer)
    {
        if (writer.Node is ReplaceRecordNode)
            return Chat.Messages.Count > 0 ? Chat.Messages[^1].Id : null;

        for (var i = 0; i < network.Connections.Length; i++)
        {
            UINodeConnection connection = network.Connections[i];

            if (!string.Equals(connection.To.Id, writer.Id, StringComparison.Ordinal)
                || !string.Equals(connection.ToPin, nameof(ReplaceRecordNode.Slice), StringComparison.Ordinal))
            {
                continue;
            }

            lock (_sync)
            {
                if (_slicesByNode.TryGetValue(connection.From.Id, out MessageSlice? slice))
                    return slice.LastMessageId;
            }

            if (connection.From.Node is MessagesNode messages)
                return ChatRecords.Slice(Chat.Messages, Chat.Records, messages.SkipStart, messages.SkipEnd, messages.Last, messages.Raw).LastMessageId;

            return null;
        }

        return writer.Node is InsertRecordNode ? Chat.Messages[^1].Id : null;
    }

    public bool HasIncomingEdge(string toNodeId, string toPin)
    {
        for (var i = 0; i < Document.Edges.Length; i++)
        {
            UINodeEdge edge = Document.Edges[i];

            if (string.Equals(edge.ToNode, toNodeId, StringComparison.Ordinal)
                && string.Equals(edge.ToPin, toPin, StringComparison.Ordinal)
                && ScenarioDependencies.FindEnabledNode(Document, edge.FromNode) is not null)
            {
                return true;
            }
        }

        return false;
    }
}
