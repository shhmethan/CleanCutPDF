using System.Text.Json;
using CleanCutPDF.Core.Infrastructure;
using CleanCutPDF.Core.Naming;
using CleanCutPDF.Core.Workspaces;

namespace CleanCutPDF.Core.Tests;

/// <summary>Exporting workspaces to a file and importing them on someone else's computer.</summary>
public sealed class WorkspaceSharingTests
{
    /// <summary>A sender with everything a workspace can have.</summary>
    private static WorkspaceCatalog Sender()
    {
        var catalog = WorkspaceCatalog.CreateDefault();
        var reference = catalog.AddField("Reference");
        reference.Type = FieldType.Choice;
        reference.Options = ["A", "B", "Other"];
        var paid = catalog.AddField("Paid by");
        paid.Condition = new FieldCondition { Field = "reference", EqualsValue = "A" };
        catalog.Fields["date"].DateFormat = "YYYY-MM-DD";
        var tax = catalog.AddWorkspace("Tax Returns");
        tax.FilenameTemplate = "{client}_{reference}_{paid_by}_{date}";
        tax.FieldKeys = ["reference", "paid_by", "date"];
        tax.FieldOverrides["paid_by"] = new FieldOverride { Default = "Cash", Required = true };
        tax.Notes = [new WorkspaceNote { Text = "Check the year", BeforeField = "reference" }];
        tax.Layout = new WorkspaceLayout { Tiles = { ["reference"] = new() { Width = 360 }, ["paid_by"] = new() { X = 360, Width = 360 }, ["date"] = new() { Y = 72 } } };
        catalog.Normalize();
        return catalog;
    }

    private static string Describe(WorkspaceCatalog catalog, string name) => JsonSerializer.Serialize(catalog.Resolve(name) with { Notes = [] });

    private static WorkspaceImportResult Import(WorkspaceCatalog into, string json, SameNameChoice sameName = SameNameChoice.KeepBoth, bool useShared = false) =>
        WorkspaceSharing.Import(into, WorkspaceSharing.Read(json), sameName, useShared);

    [Fact]
    public void A_workspace_arrives_complete_with_only_the_fields_it_needs()
    {
        var sender = Sender();
        var json = WorkspaceSharing.Export(sender, ["Tax Returns"]);
        Assert.Equal(["reference", "paid_by", "date"], WorkspaceSharing.Read(json).Fields.Keys);

        var receiver = WorkspaceCatalog.CreateDefault();
        var legal = Describe(receiver, "Legal");
        Assert.Equal(["Date"], WorkspaceSharing.Check(receiver, WorkspaceSharing.Read(json)).ChangedFields);
        Assert.Equal(["Tax Returns"], Import(receiver, json, useShared: true).Added);
        Assert.Equal(Describe(sender, "Tax Returns"), Describe(receiver, "Tax Returns"));
        Assert.Equal(("Check the year", "reference"), (receiver.Resolve("Tax Returns").Notes.Single().Text, receiver.Resolve("Tax Returns").Notes.Single().BeforeField));
        Assert.NotEqual(legal, Describe(receiver, "Legal")); // The date format was accepted for all workspaces.

        // Again: nothing to add and nothing to ask.
        var check = WorkspaceSharing.Check(receiver, WorkspaceSharing.Read(json));
        Assert.Empty(check.SameName);
        Assert.Empty(check.ChangedFields);
        Assert.Equal(["Tax Returns"], Import(receiver, json).AlreadyHere);
        Assert.Equal(3, receiver.Workspaces.Count);
    }

    [Fact]
    public void Keeping_my_fields_leaves_my_other_workspaces_exactly_as_they_were()
    {
        var sender = Sender();
        sender.Fields["description"].Label = "What is it";
        sender.Fields["description"].Default = "1040";
        sender.Workspaces.Single(w => w.Name == "Tax Returns").AssignField("description");
        var receiver = WorkspaceCatalog.CreateDefault();
        var (accounting, legal) = (Describe(receiver, "Accounting"), Describe(receiver, "Legal"));
        Import(receiver, WorkspaceSharing.Export(sender, ["Tax Returns"]));
        Assert.Equal((accounting, legal), (Describe(receiver, "Accounting"), Describe(receiver, "Legal")));
        var tax = receiver.Resolve("Tax Returns");
        Assert.Equal(("What is it", "1040", "M-D-YYYY"), (tax.Field("description")!.Label, tax.Field("description")!.Default, tax.Field("date")!.DateFormat));
        Assert.Equal(("Cash", true), (tax.Field("paid_by")!.Default, tax.Field("paid_by")!.Required));
    }

    [Theory]
    [InlineData(SameNameChoice.KeepBoth)]
    [InlineData(SameNameChoice.Replace)]
    public void The_same_name_is_kept_beside_or_replaced_and_accounting_stays_permanent(SameNameChoice choice)
    {
        var sender = Sender();
        sender.Find("Accounting").FilenameTemplate = "{date}_{client}";
        var json = WorkspaceSharing.Export(sender, sender.WorkspaceNames.ToList());
        var receiver = WorkspaceCatalog.CreateDefault();
        Assert.Equal(["Accounting"], WorkspaceSharing.Check(receiver, WorkspaceSharing.Read(json)).SameName.Except(["Legal"])); // Legal differs only by the date format.
        var result = Import(receiver, json, choice);
        if (choice == SameNameChoice.Replace)
        {
            Assert.Contains("Accounting", result.Replaced);
            Assert.Equal("{date}_{client}", receiver.Find("Accounting").FilenameTemplate);
        }
        else
        {
            Assert.Contains("Accounting (2)", result.Added);
            Assert.Equal("{client}_{revoked}_{agency_description}_{date}", receiver.Find("Accounting").FilenameTemplate);
            Assert.False(receiver.Find("Accounting (2)").Permanent);
        }

        Assert.True(receiver.Find("Accounting").Permanent);
        Assert.True(receiver.Fields["date"].System);
        Assert.Equal(receiver.Workspaces.Count, receiver.WorkspaceNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void A_different_field_with_the_same_key_gets_its_own_key_everywhere()
    {
        var receiver = WorkspaceCatalog.CreateDefault();
        receiver.AddField("Reference").Placeholder = "mine"; // Text here, a list in the file.
        var json = WorkspaceSharing.Export(Sender(), ["Tax Returns"]);
        Import(receiver, json, useShared: true);
        Assert.Equal((FieldType.Text, "mine"), (receiver.Fields["reference"].Type, receiver.Fields["reference"].Placeholder));
        var tax = receiver.Find("Tax Returns");
        Assert.Equal(["reference_2", "paid_by", "date"], tax.FieldKeys);
        Assert.Equal("{client}_{reference_2}_{paid_by}_{date}", tax.FilenameTemplate);
        Assert.Equal("reference_2", receiver.Fields["paid_by"].Condition!.Field);
        Assert.Equal("reference_2", tax.Notes.Single().BeforeField);
        Assert.Equal(360, tax.Layout!.Tiles["reference_2"].Width);
        var resolved = receiver.Resolve("Tax Returns");
        var values = new PartValues { ["reference_2"] = "A", ["paid_by"] = "Cash", ["date"] = "2026-08-05" };
        Assert.Equal("Smith_A_Cash_2026-08-05", FilenameBuilder.Render(resolved.FilenameTemplate, FilenameBuilder.BuildTokens(resolved, "Smith", values)));

        var fields = receiver.Fields.Count;
        Import(receiver, json); // A second time finds the field it made before.
        Assert.Equal(fields, receiver.Fields.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"licenses\": {}}")]
    [InlineData("{\"format\": \"cleancutpdf-workspaces\", \"version\": 1, \"fields\": {}, \"workspaces\": []}")]
    [InlineData("{\"format\": \"cleancutpdf-workspaces\", \"version\": 1, \"fields\": {}, \"workspaces\": [null]}")]
    [InlineData("{\"format\": \"cleancutpdf-workspaces\", \"version\": 1, \"fields\": {\"a\": null}, \"workspaces\": [{\"name\": \"X\"}]}")]
    [InlineData("{\"format\": \"cleancutpdf-workspaces\", \"version\": 1, \"fields\": {}, \"workspaces\": [{\"name\": \"X\"}, {\"name\": \"x\"}]}")]
    [InlineData("{\"format\": \"cleancutpdf-workspaces\", \"version\": 2, \"fields\": {}, \"workspaces\": [{\"name\": \"X\"}]}")]
    public void Other_files_and_damaged_ones_are_refused_with_a_reason(string json) =>
        Assert.NotEmpty(Assert.Throws<WorkspaceEditException>(() => WorkspaceSharing.Read(json)).Message);

    [Fact]
    public void A_file_with_missing_parts_still_makes_a_usable_workspace()
    {
        var receiver = WorkspaceCatalog.CreateDefault();
        Import(receiver, """
        {"format": "cleancutpdf-workspaces", "version": 1,
         "fields": {"x": {"label": null, "options": null, "date_format": "nonsense", "system": true}},
         "workspaces": [{"name": " New\n ", "permanent": true, "client_label": null, "filename_template": null, "field_keys": ["x", "gone", null],
                         "field_overrides": {"x": null}, "notes": [null, {"text": "Hi", "before_field": null}], "layout": {"tiles": {"x": null}}}]}
        """);
        var workspace = receiver.Find("New");
        Assert.False(workspace.Permanent);
        Assert.False(receiver.Fields["x"].System);
        Assert.Equal(["x"], workspace.FieldKeys);
        Assert.Equal("x", receiver.Resolve("New").Fields.Single().Label);
    }

    [Fact]
    public async Task Importing_saves_a_backup_and_survives_a_restart()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var store = new WorkspaceStore(paths);
        await store.SaveAsync();
        var before = await File.ReadAllTextAsync(paths.WorkspacesFile);
        await store.ImportAsync(WorkspaceSharing.Read(WorkspaceSharing.Export(Sender(), ["Tax Returns"])), SameNameChoice.KeepBoth, true);
        Assert.Equal(before, await File.ReadAllTextAsync(Directory.GetFiles(Path.Combine(temp.Path, "backups")).Single()));
        var again = new WorkspaceStore(paths);
        await again.LoadAsync();
        Assert.Equal(Describe(store.Catalog, "Tax Returns"), Describe(again.Catalog, "Tax Returns"));
    }
}
