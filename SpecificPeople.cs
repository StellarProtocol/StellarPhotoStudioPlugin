using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio;

/// <summary>Hide › SPECIFIC PEOPLE mode (approved prototype "photostudio-hide-person").</summary>
internal enum SpecificMode
{
    /// <summary>Hide the listed people (on top of the PEOPLE switches).</summary>
    Hide = 0,
    /// <summary>Show only the listed people; everyone else is hidden.</summary>
    ShowOnly = 1,
}

/// <summary>One listed person: who, and what the row shows of them (the name is remembered while they are away). The text
/// fields are the row's cached strings, rebuilt by the panel on a language / theme change.</summary>
internal sealed class SpecificPerson
{
    public SpecificPerson(EntityId id, string name, PersonKind kind, bool self)
    {
        Id = id; Name = name; Kind = kind; Self = self;
    }

    public EntityId Id { get; }
    public string Name { get; }
    public PersonKind Kind { get; }
    public bool Self { get; }

    internal string? Label, AwayLabel, MetresText;
    internal int MetresShown = int.MinValue;

    internal void ClearTexts()
    {
        Label = AwayLabel = MetresText = null;
        MetresShown = int.MinValue;
    }
}

/// <summary>
/// The two lists behind Hide › SPECIFIC PEOPLE: "Hide these" (you are never on it — the Me switch covers you) and "Show
/// only these" (starts with just You). Each mode keeps its own list while you flip between them; nothing persists.
/// The framework (<c>IPersonVisibility</c>) is the truth for who is hidden — <see cref="Reconcile"/> follows its changes
/// (posing someone, the scene ending). Pure — unit-tested. Main thread.
/// </summary>
internal sealed class SpecificPeople
{
    /// <summary>Rows the panel has slots for; a full list offers nobody more.</summary>
    public const int MaxListed = 20;

    private readonly List<SpecificPerson> _hide = new();
    private readonly List<SpecificPerson> _keep = new();
    private bool _keepStarted;

    public SpecificMode Mode { get; private set; }

    /// <summary>The list of the current mode, in the order people were added.</summary>
    public IReadOnlyList<SpecificPerson> Current => Mode == SpecificMode.Hide ? _hide : _keep;

    /// <summary>The "Hide these" list (pushed as the framework's hidden list in both modes).</summary>
    public IReadOnlyList<SpecificPerson> HideList => _hide;

    /// <summary>The "Show only these" list.</summary>
    public IReadOnlyList<SpecificPerson> KeepList => _keep;

    /// <summary>True while either list holds anyone or show-only is on.</summary>
    public bool HoldsAny => _hide.Count > 0 || Mode == SpecificMode.ShowOnly;

    /// <summary>Flips the mode. The first switch to Show only (since the last <see cref="Clear"/>) starts its list with
    /// <paramref name="self"/>. False when already in that mode.</summary>
    public bool SetMode(SpecificMode mode, SpecificPerson self)
    {
        if (mode == Mode) return false;
        Mode = mode;
        if (mode == SpecificMode.ShowOnly && !_keepStarted)
        {
            _keepStarted = true;
            if (_keep.Count == 0) _keep.Add(self);
        }
        return true;
    }

    /// <summary>True when the picker offers <paramref name="id"/>: not already listed, and in Hide mode never you.</summary>
    public bool Offers(EntityId id, bool self) =>
        !(Mode == SpecificMode.Hide && self) && IndexOf(Current, id) < 0 && Current.Count < MaxListed;

    /// <summary>Adds to the current list; false when offered nothing (see <see cref="Offers"/>).</summary>
    public bool Add(SpecificPerson person)
    {
        if (!Offers(person.Id, person.Self)) return false;
        (Mode == SpecificMode.Hide ? _hide : _keep).Add(person);
        return true;
    }

    /// <summary>Removes from the current list (✕).</summary>
    public bool Remove(EntityId id)
    {
        var list = Mode == SpecificMode.Hide ? _hide : _keep;
        var i = IndexOf(list, id);
        if (i < 0) return false;
        list.RemoveAt(i);
        return true;
    }

    /// <summary>Both lists empty, back to Hide these; the next Show only starts with You again.</summary>
    public void Clear()
    {
        _hide.Clear();
        _keep.Clear();
        _keepStarted = false;
        Mode = SpecificMode.Hide;
    }

    /// <summary>Follows the framework after a change it made: someone posed (off the hide list / onto the keep list) or the
    /// scene ended (show-only off + nothing hidden = everything cleared). <paramref name="lookup"/> names a person the
    /// framework added (null = unknown). True when anything changed.</summary>
    public bool Reconcile(IReadOnlyCollection<EntityId> hidden, IReadOnlyCollection<EntityId>? keep,
        Func<EntityId, SpecificPerson?> lookup)
    {
        if (Mode == SpecificMode.ShowOnly && keep is null)
        {
            Clear();
            return true;
        }
        var changed = _hide.RemoveAll(p => !Has(hidden, p.Id)) > 0;
        if (Mode != SpecificMode.ShowOnly || keep is null) return changed;
        changed |= _keep.RemoveAll(p => !Has(keep, p.Id)) > 0;
        foreach (var id in keep)
        {
            if (IndexOf(_keep, id) >= 0) continue;
            _keep.Add(lookup(id) ?? new SpecificPerson(id, "", PersonKind.Player, false));
            changed = true;
        }
        return changed;
    }

    /// <summary>The ids of <paramref name="list"/> (allocates — called on a change only).</summary>
    public static EntityId[] Ids(IReadOnlyList<SpecificPerson> list)
    {
        var ids = new EntityId[list.Count];
        for (var i = 0; i < ids.Length; i++) ids[i] = list[i].Id;
        return ids;
    }

    private static bool Has(IReadOnlyCollection<EntityId> set, EntityId id)
    {
        foreach (var x in set)
            if (x == id) return true;
        return false;
    }

    private static int IndexOf(IReadOnlyList<SpecificPerson> list, EntityId id)
    {
        for (var i = 0; i < list.Count; i++)
            if (list[i].Id == id) return i;
        return -1;
    }
}
