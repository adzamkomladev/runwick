using P = Runwick.Management.ManagementPermissions;

namespace Runwick.Dashboard.Pages;

internal sealed class StorePage : DashboardPage
{
    public static readonly StorePage Instance = new();

    public override string Component => "Store";

    public override string Permission => P.SettingsRead;

    protected override bool SupportsNotifications => false;

    public override IReadOnlyDictionary<string, string> Props { get; } = Pages.Props.Of(("snapshot", P.SettingsRead), ("workflows", P.WorkflowsRead));

    protected override async Task<object?> LoadAsync(DashboardRequest r, string prop) => prop == "workflows"
        // How many workflow runs the store holds, by state (the provider diagnostics do not size the workflow tables).
        ? r.Has(P.WorkflowsRead) ? await WorkflowsPage.Stats(r, filtered: false) : null
        : await r.Session.GetStoreSnapshotAsync(r.Caller, r.Ct);
}
