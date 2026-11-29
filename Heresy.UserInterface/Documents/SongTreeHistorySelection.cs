using System;
using System.Collections.Generic;

using Heresy.Core.Objects;

namespace Heresy.UserInterface.Documents;

/// <summary>Detached selection metadata. A path distinguishes repeated
/// occurrences; a live ID fallback handles reorganized trees. Selection
/// never participates in authored checkpoint equality.</summary>
public sealed class SongTreeHistorySelection
{
    private readonly int[] _path;
    private readonly ObjectId? _id;
    private readonly string _name;

    private SongTreeHistorySelection(int[] path, SongTreeNode node)
    {
        _path = path;
        _id = (node as SongTreeObject)?.ObjectId;
        _name = node.Name;
    }

    public static SongTreeHistorySelection? Capture(SongDocument document, SongTreeNode? node)
    {
        if (node is null) return null;
        List<int> path = [];
        bool Find(SongTreeNode current)
        {
            if (ReferenceEquals(current, node)) return true;
            if (current is SongTreeFolder folder)
                for (int i = 0; i < folder.Children.Count; i++)
                {
                    path.Add(i);
                    if (Find(folder.Children[i])) return true;
                    path.RemoveAt(path.Count - 1);
                }
            return false;
        }
        return Find(document.Root) ? new(path.ToArray(), node) : null;
    }

    public SongTreeNode? Resolve(SongDocument document)
    {
        SongTreeNode current = document.Root;
        foreach (int index in _path)
        {
            if (current is not SongTreeFolder folder || index >= folder.Children.Count)
                return Fallback(document.Root);
            current = folder.Children[index];
        }
        if (_id is ObjectId id)
            return current is SongTreeObject obj && obj.ObjectId == id
                ? current : Fallback(document.Root);
        return current is SongTreeFolder && current.Name == _name ? current : null;
    }

    private SongTreeNode? Fallback(SongTreeNode current)
    {
        if (_id is not ObjectId id) return null;
        if (current is SongTreeObject obj && obj.ObjectId == id) return current;
        if (current is SongTreeFolder folder)
            foreach (SongTreeNode child in folder.Children)
                if (Fallback(child) is SongTreeNode match) return match;
        return null;
    }
}
