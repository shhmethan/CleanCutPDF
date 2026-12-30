using System.Text.Json;

namespace CleanCutPDF.Core.Workspaces;

/// <summary>What to do with a workspace whose name is already used here for a different one.</summary>
public enum SameNameChoice { KeepBoth, Replace }

/// <summary>What importing a file would run into, so it can be asked about before anything changes.</summary>
/// <param name="SameName">Names used here by a different workspace.</param>
/// <param name="ChangedFields">Labels of fields that are set up differently here.</param>
public sealed record WorkspaceImportCheck(IReadOnlyList<string> SameName, IReadOnlyList<string> ChangedFields);

/// <param name="Added">New workspaces, under the names they got.</param>
/// <param name="AlreadyHere">Workspaces that are identical to the ones here.</param>
public sealed record WorkspaceImportResult(IReadOnlyList<string> Added, IReadOnlyList<string> Replaced, IReadOnlyList<string> AlreadyHere);

/// <summary>
/// Workspaces in a file that can be given to someone else: the workspaces and the fields they use,
/// and nothing about clients, PDFs, folders, or the license.
/// </summary>
public static class WorkspaceSharing
{
    public const string Extension = "ccworkspace";
    public const long MaxFileBytes = 5 * 1024 * 1024;
    private const string FormatName = "cleancutpdf-workspaces";
    private const int FormatVersion = 1;

    private sealed class ShareFile
    {
        public string? Format { get; set; }
        public int Version { get; set; }
        public Dictionary<string, FieldDefinition?>? Fields { get; set; }
        public List<WorkspaceDefinition?>? Workspaces { get; set; }
    }

    public static string Export(WorkspaceCatalog catalog, IReadOnlyCollection<string> names)
    {
        var workspaces = catalog.Workspaces.Where(w => names.Contains(w.Name)).ToList();
        var fields = new Dictionary<string, FieldDefinition?>();
        void Add(string key)
        {
            if (catalog.Fields.TryGetValue(key, out var field) && fields.TryAdd(key, field) && field.Condition is { } condition)
            {
                Add(condition.Field); // "Show only when" needs the field it looks at.
            }
        }

        workspaces.SelectMany(w => w.FieldKeys).ToList().ForEach(Add);
        return JsonSerializer.Serialize(new ShareFile
        {
            Format = FormatName, Version = FormatVersion, Fields = fields, Workspaces = [.. workspaces]
        }, WorkspaceStore.JsonOptions);
    }

    /// <summary>Reads and checks a shared file. Throws <see cref="WorkspaceEditException"/> with a message for the user.</summary>
    public static WorkspaceCatalog Read(string json)
    {
        ShareFile? file;
        try
        {
            file = JsonSerializer.Deserialize<ShareFile>(json, WorkspaceStore.JsonOptions);
        }
        catch (JsonException)
        {
            file = null;
        }

        if (file?.Format != FormatName || file.Workspaces is null || file.Fields is null)
        {
            throw new WorkspaceEditException("This is not a CleanCutPDF workspace file, or it is damaged.");
        }

        if (file.Version > FormatVersion)
        {
            throw new WorkspaceEditException("This file was made by a newer version of CleanCutPDF. Update CleanCutPDF, then import it again.");
        }

        var catalog = new WorkspaceCatalog { Revision = WorkspaceCatalog.CurrentRevision };
        foreach (var (key, field) in file.Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(key) || key.Any(c => c is '{' or '}' || char.IsControl(c)) || !Enum.IsDefined(field.Type))
            {
                throw new WorkspaceEditException("This workspace file is damaged: one of its fields cannot be read.");
            }

            field.Key = key;
            field.System = false;
            field.Label = string.IsNullOrWhiteSpace(field.Label) ? key : field.Label;
            field.Placeholder ??= "";
            field.Default ??= "";
            field.Color ??= "";
            field.Options = field.Options?.Where(o => o is not null).ToList() ?? [];
            field.Condition = string.IsNullOrWhiteSpace(field.Condition?.Field) ? null : field.Condition;
            field.DateFormat = FieldDefinition.DateFormats.Contains(field.DateFormat) ? field.DateFormat : FieldDefinition.DefaultDateFormat;
            catalog.Fields[key] = field;
        }

        foreach (var workspace in file.Workspaces)
        {
            var name = new string((workspace?.Name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (workspace is null || name.Length == 0)
            {
                throw new WorkspaceEditException("This workspace file is damaged: one of its workspaces has no name.");
            }

            if (catalog.Workspaces.Any(w => SameText(w.Name, name)))
            {
                throw new WorkspaceEditException($"This workspace file is damaged: it contains “{name}” twice.");
            }

            workspace.Name = name;
            workspace.Permanent = false;
            workspace.ClientLabel = string.IsNullOrWhiteSpace(workspace.ClientLabel) ? "Client Name" : workspace.ClientLabel;
            workspace.Summary ??= "";
            workspace.FilenameTemplate = string.IsNullOrWhiteSpace(workspace.FilenameTemplate) ? "{client}_{date}" : workspace.FilenameTemplate;
            workspace.FieldKeys = workspace.FieldKeys?.Where(k => k is not null && catalog.Fields.ContainsKey(k)).Distinct().ToList() ?? [];
            workspace.FieldOverrides = workspace.FieldOverrides?.Where(o => o.Value is not null).ToDictionary() ?? [];
            workspace.Notes = workspace.Notes?.Where(n => !string.IsNullOrWhiteSpace(n?.Text)).ToList() ?? [];
            if (workspace.Layout is { } layout)
            {
                layout.Tiles = layout.Tiles?.Where(t => t.Value is not null).ToDictionary() ?? [];
            }

            catalog.Workspaces.Add(workspace);
        }

        return catalog.Workspaces.Count > 0 ? catalog : throw new WorkspaceEditException("This file contains no workspaces.");
    }

    public static WorkspaceImportCheck Check(WorkspaceCatalog catalog, WorkspaceCatalog shared) => new(
        shared.Workspaces.Where(w => Existing(catalog, w.Name) is { } mine && !SameWorkspace(catalog, mine, shared, w)).Select(w => w.Name).ToList(),
        shared.Fields.Values.Where(f => catalog.Fields.TryGetValue(f.Key, out var mine) && !IsSeparateField(mine, f) && !SameSetup(mine, f))
            .Select(f => catalog.Fields[f.Key].Label).ToList());

    /// <summary>Adds the shared workspaces to <paramref name="catalog"/>.</summary>
    /// <param name="useSharedFields">
    /// True: fields that differ get the shared setup, in every workspace that uses them. False: the fields here stay as they are.
    /// Labels, defaults, required, and autofill are kept per workspace, so those never change another workspace.
    /// </param>
    public static WorkspaceImportResult Import(WorkspaceCatalog catalog, WorkspaceCatalog shared, SameNameChoice sameName, bool useSharedFields)
    {
        var same = shared.Workspaces.Where(w => Existing(catalog, w.Name) is { } mine && SameWorkspace(catalog, mine, shared, w)).ToHashSet();

        // A custom field that only happens to have the same key gets a new one.
        var keys = new Dictionary<string, string>();
        foreach (var field in shared.Fields.Values)
        {
            var key = field.Key;
            if (catalog.Fields.TryGetValue(key, out var mine) && IsSeparateField(mine, field))
            {
                for (var n = 2; catalog.Fields.TryGetValue(key, out mine) || shared.Fields.ContainsKey(key); n++)
                {
                    if (mine is not null && !IsSeparateField(mine, field) && SameSetup(mine, field) && SameText(mine.Label, field.Label))
                    {
                        break; // Imported before.
                    }

                    key = $"{field.Key}_{n}";
                }
            }

            keys[field.Key] = key;
        }

        var wanted = shared.Workspaces.Except(same).ToList();
        foreach (var field in shared.Fields.Values)
        {
            var copy = field.Clone();
            copy.Key = keys[field.Key];
            if (copy.Condition is { } condition)
            {
                condition.Field = keys.GetValueOrDefault(condition.Field, condition.Field);
            }

            if (!catalog.Fields.TryGetValue(copy.Key, out var mine))
            {
                catalog.Fields[copy.Key] = copy;
            }
            else if (useSharedFields)
            {
                (copy.Label, copy.Default, copy.Autofill, copy.Required, copy.System) = (mine.Label, mine.Default, mine.Autofill, mine.Required, mine.System);
                catalog.Fields[copy.Key] = copy;
            }
        }

        var (added, replaced) = (new List<string>(), new List<string>());
        foreach (var source in wanted)
        {
            var workspace = Convert(source, shared, catalog, keys);
            var index = catalog.Workspaces.FindIndex(w => SameText(w.Name, source.Name));
            if (index >= 0 && sameName == SameNameChoice.Replace)
            {
                workspace.Name = catalog.Workspaces[index].Name;
                workspace.Permanent = catalog.Workspaces[index].Permanent;
                catalog.Workspaces[index] = workspace;
                replaced.Add(workspace.Name);
                continue;
            }

            for (var n = 2; Existing(catalog, workspace.Name) is not null; n++)
            {
                workspace.Name = $"{source.Name} ({n})";
            }

            catalog.Workspaces.Add(workspace);
            added.Add(workspace.Name);
        }

        catalog.Normalize();
        return new WorkspaceImportResult(added, replaced, same.Select(w => w.Name).ToList());
    }

    /// <summary>A copy of the workspace that uses the field keys of <paramref name="catalog"/> and behaves as it did where it came from.</summary>
    private static WorkspaceDefinition Convert(WorkspaceDefinition source, WorkspaceCatalog shared, WorkspaceCatalog catalog, Dictionary<string, string> keys)
    {
        string Key(string key) => keys.GetValueOrDefault(key, key);
        // One pass, so a new key can never be mistaken for another old one.
        var template = System.Text.RegularExpressions.Regex.Replace(source.FilenameTemplate, @"\{([^{}]+)\}", m => "{" + Key(m.Groups[1].Value) + "}");
        var overrides = new Dictionary<string, FieldOverride>();
        foreach (var key in source.FieldKeys)
        {
            var (field, mine) = (shared.Fields[key], catalog.Fields[Key(key)]);
            var o = source.FieldOverrides.GetValueOrDefault(key);
            var result = new FieldOverride
            {
                Default = Different(o?.Default ?? field.Default, mine.Default),
                Label = Different(o?.Label ?? field.Label, mine.Label),
                Autofill = (o?.Autofill ?? field.Autofill) is var autofill && autofill != mine.Autofill ? autofill : null,
                Required = (o?.Required ?? field.Required) is var required && required != mine.Required ? required : null
            };
            if (result is not { Default: null, Label: null, Autofill: null, Required: null })
            {
                overrides[Key(key)] = result;
            }
        }

        var layout = source.Layout?.Clone();
        if (layout is not null)
        {
            layout.Tiles = layout.Tiles.ToDictionary(t => Key(t.Key), t => t.Value);
        }

        return new WorkspaceDefinition
        {
            Name = source.Name, ClientLabel = source.ClientLabel, Summary = source.Summary, FilenameTemplate = template,
            FieldKeys = source.FieldKeys.Select(Key).ToList(), FieldOverrides = overrides, Layout = layout,
            Notes = source.Notes.Select(n => new WorkspaceNote { Text = n.Text, BeforeField = Key(n.BeforeField ?? WorkspaceNote.EndOfForm) }).ToList()
        };

        static string? Different(string value, string mine) => value == mine ? null : value;
    }

    private static WorkspaceDefinition? Existing(WorkspaceCatalog catalog, string name) => catalog.Workspaces.Find(w => SameText(w.Name, name));

    /// <summary>Custom fields of different types share a key by chance ("Reference" as text here, as a date there).</summary>
    private static bool IsSeparateField(FieldDefinition mine, FieldDefinition shared) => !mine.System && mine.Type != shared.Type;

    /// <summary>The same apart from what each workspace can set for itself.</summary>
    private static bool SameSetup(FieldDefinition left, FieldDefinition right)
    {
        static string Text(FieldDefinition field)
        {
            var copy = field.Clone();
            (copy.Key, copy.Label, copy.Default, copy.Autofill, copy.Required, copy.System) = ("", "", "", false, false, false);
            (copy.Tooltip, copy.Placement) = (copy.Tooltip ?? "", copy.Placement ?? "");
            return JsonSerializer.Serialize(copy, WorkspaceStore.JsonOptions);
        }

        return Text(left) == Text(right);
    }

    private static bool SameWorkspace(WorkspaceCatalog catalog, WorkspaceDefinition mine, WorkspaceCatalog shared, WorkspaceDefinition theirs)
    {
        // Resolved, so it does not matter whether a default sits on the field or on the workspace.
        static string Text(WorkspaceCatalog source, WorkspaceDefinition workspace)
        {
            var resolved = source.Resolve(workspace.Name);
            var fields = resolved.Fields.Select(f =>
            {
                (f.System, f.Tooltip, f.Placement) = (false, f.Tooltip ?? "", f.Placement ?? "");
                return f;
            });
            return JsonSerializer.Serialize(new
            {
                resolved.ClientLabel, resolved.Summary, resolved.FilenameTemplate, Fields = fields, resolved.Layout,
                Notes = resolved.Notes.Select(n => new { n.Text, n.BeforeField })
            }, WorkspaceStore.JsonOptions);
        }

        return Text(catalog, mine) == Text(shared, theirs);
    }

    private static bool SameText(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
