"""Behavioral checks for the generated route authorization reference."""

from __future__ import annotations

from contextlib import redirect_stderr, redirect_stdout
import importlib.util
import io
from pathlib import Path
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[1] / "render-route-authorization-reference.py"
spec = importlib.util.spec_from_file_location("render_route_authorization_reference_under_test", SCRIPT)
assert spec is not None and spec.loader is not None
reference = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = reference
spec.loader.exec_module(reference)


ROUTES = '''
namespace Meridian.Contracts.Api;
public static class UiApiRoutes
{
    public const string ItemsRun = "/api/workstation/items/runs";
    public const string ItemById = "/api/workstation/items/{itemId:guid}";
    public const string ItemQueue = "/api/workstation/items/queue";
}
'''

ROLES = '''
namespace Meridian.Identity.Auth;
public static class RolePermissions
{
    private const UserPermission AdminPermissions =
        UserPermission.ViewThings |
        UserPermission.ManageThings |
        UserPermission.ManageUsers;
    private const UserPermission DeveloperPermissions =
        AdminPermissions & ~(UserPermission.ManageUsers);
    private const UserPermission ViewerPermissions = UserPermission.ViewThings;

    public static UserPermission For(UserRole role) => (role switch
    {
        UserRole.Admin => AdminPermissions,
        UserRole.Developer => DeveloperPermissions,
        UserRole.Viewer => ViewerPermissions,
        UserRole.Nobody => UserPermission.None,
        _ => UserPermission.None
    }) | ObservationPermissionsFor(role);

    private static UserPermission ObservationPermissionsFor(UserRole role) => role switch
    {
        UserRole.Nobody or UserRole.Viewer => UserPermission.ViewExtras,
        _ => UserPermission.None
    };
}
'''

ENDPOINTS = '''
public static partial class WorkstationEndpoints
{
    private static void MapItemEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ItemsRun), async (ItemRequest request, HttpContext context) =>
        {
            if (request is null)
            {
                return Results.BadRequest(new { error = "missing" });
            }
            return Results.Problem("not registered", statusCode: StatusCodes.Status501NotImplemented);
        })
        .WithName("CreateItemRun").RequireAnyPermission(UserPermission.ManageThings, UserPermission.ManageUsers)
        .Produces<ItemRunDto>(201)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .RequireWorkstationTenantCompanyScope();

        group.MapGet(WorkstationSubroute(UiApiRoutes.ItemById), async (Guid itemId, HttpContext context) =>
            await ReadItemAsync(itemId, context).ConfigureAwait(false))
        .WithName("GetItem").RequirePermission(UserPermission.ViewThings);

        MapQueueEndpoints(group, jsonOptions);
    }

    private static void MapQueueEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapDelete(WorkstationSubroute(UiApiRoutes.ItemQueue) + "/bulk", (HttpContext context) => Results.Ok())
        .WithName("ClearQueue").RequireAllPermissions(UserPermission.ManageThings, UserPermission.ManageUsers);
    }

    // Never called from the entry method, so it must not appear in the table.
    private static void MapUnusedItemEndpoints(RouteGroupBuilder group, JsonSerializerOptions jsonOptions)
    {
        group.MapPost(WorkstationSubroute(UiApiRoutes.ItemsRun), (HttpContext context) => Results.Ok())
        .WithName("StaleDuplicate");
    }

    private static async Task<IResult> ReadItemAsync(Guid itemId, HttpContext context)
    {
        if (itemId == Guid.Empty)
        {
            return ApiProblemDetails.Conflict(context, "empty");
        }
        return Results.NotFound();
    }
}
'''

SURFACE = reference.Surface(
    key="items",
    title="Items",
    source_glob="src/Endpoints/WorkstationEndpoints*.cs",
    entry_method="MapItemEndpoints",
    output="docs/reference/items.md",
)


APP_ROUTES = ROUTES.replace(
    '    public const string ItemQueue = "/api/workstation/items/queue";',
    '    public const string ItemQueue = "/api/workstation/items/queue";\n'
    '    public const string Ledger = "/api/ledger/things";\n'
    '    public const string LedgerThing = Ledger + "/{thingId:guid}";\n'
    '    public const string LedgerThingPost = LedgerThing + "/post";\n'
    '    public const string Other = "/api/other";')

APP_ENDPOINTS = '''
public static partial class ThingEndpoints
{
    public static void MapThingEndpoints(this WebApplication app, JsonSerializerOptions jsonOptions)
    {
        MapThingWrites(app, jsonOptions);
        app.MapThingReads();

        app.MapGet(UiApiRoutes.Other, () => Results.Ok())
        .WithName("OutsideFamily").RequirePermission(UserPermission.ViewThings);
    }

    private static void MapThingWrites(WebApplication app, JsonSerializerOptions jsonOptions)
    {
        app.MapPost(UiApiRoutes.LedgerThingPost, (HttpContext context) => Results.Conflict())
        .WithName("PostThing").RequireAnyPermission(UserPermission.ManageThings)
        .RequireFundScopedWriteTenant()
        .RequireRateLimiting(UiEndpoints.MutationRateLimitPolicy);
    }

    public static void MapThingReads(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("").WithTags("Things");
        group.RequireWorkstationTenantScope();

        group.MapGet(UiApiRoutes.LedgerThing, (Guid thingId) => Results.NotFound())
        .WithName("GetThing").RequirePermission(UserPermission.ViewThings)
        .RequireWorkstationTenantCompanyScope();
    }
}
'''

APP_SURFACE = reference.Surface(
    key="things",
    title="Things",
    source_glob="src/Endpoints/*.cs",
    entry_method=("MapThingEndpoints",),
    output="docs/reference/things.md",
    route_prefixes=("/api/ledger/things",),
    inherited_scope="",
)


class RouteAuthorizationReferenceTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.write(reference.ROUTES_FILE, ROUTES)
        self.write(reference.ROLE_FILE, ROLES)
        self.write("src/Endpoints/WorkstationEndpoints.Items.cs", ENDPOINTS)

    def write(self, relative, text):
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path

    def test_role_sets_evaluate_union_difference_and_observation_arms(self):
        roles = reference.load_role_permissions(self.root)
        self.assertEqual(roles["Admin"], {"ViewThings", "ManageThings", "ManageUsers"})
        self.assertEqual(roles["Developer"], {"ViewThings", "ManageThings"})
        self.assertEqual(roles["Viewer"], {"ViewThings", "ViewExtras"})
        self.assertEqual(roles["Nobody"], {"ViewExtras"})

    def test_routes_follow_live_registration_only(self):
        routes = reference.collect(self.root, SURFACE)
        self.assertEqual([item.name for item in routes], ["CreateItemRun", "GetItem", "ClearQueue"])
        self.assertNotIn("StaleDuplicate", [item.name for item in routes])

    def test_route_paths_permissions_roles_and_refusals(self):
        create, get, clear = reference.collect(self.root, SURFACE)

        self.assertEqual((create.method, create.route), ("POST", "/api/workstation/items/runs"))
        self.assertEqual(create.mode, "any")
        self.assertEqual(create.roles, ("Admin", "Developer"))
        self.assertTrue(create.company_scope)
        self.assertEqual(create.declared, ("201 ItemRunDto", "409"))
        self.assertEqual(create.refusals, (400, 401, 403, 501))

        # Constraints are normalized; refusals include a directly called IResult helper.
        self.assertEqual(get.route, "/api/workstation/items/{itemId}")
        self.assertEqual(get.roles, ("Admin", "Developer", "Viewer"))
        self.assertEqual(get.helpers, ("ReadItemAsync",))
        self.assertEqual(get.refusals, (401, 403, 404, 409))
        self.assertFalse(get.company_scope)

        # Literal suffixes compose with the constant; all-of requires every permission.
        self.assertEqual((clear.method, clear.route), ("DELETE", "/api/workstation/items/queue/bulk"))
        self.assertEqual(clear.mode, "all")
        self.assertEqual(clear.roles, ("Admin",))

    def test_check_detects_drift_after_a_permission_change(self):
        output = self.write(SURFACE.output, "# Items\n\n"
                            + reference.begin_marker(SURFACE) + "\n" + reference.end_marker(SURFACE) + "\n")
        rendered = reference.update_document(
            output.read_text(encoding="utf-8"), reference.render(SURFACE, reference.collect(self.root, SURFACE)), SURFACE)
        output.write_text(rendered, encoding="utf-8")
        self.assertIn("`ManageThings` or `ManageUsers`", rendered)
        self.assertIn("| GET | `/api/workstation/items/{itemId}` |", rendered)

        # Same source -> no change; widened permission -> stale.
        self.assertEqual(
            reference.update_document(rendered, reference.render(SURFACE, reference.collect(self.root, SURFACE)), SURFACE),
            rendered)
        source = self.root / "src/Endpoints/WorkstationEndpoints.Items.cs"
        source.write_text(ENDPOINTS.replace(
            'RequirePermission(UserPermission.ViewThings)', 'RequirePermission(UserPermission.ViewExtras)'), encoding="utf-8")
        regenerated = reference.update_document(
            rendered, reference.render(SURFACE, reference.collect(self.root, SURFACE)), SURFACE)
        self.assertNotEqual(regenerated, rendered)
        self.assertIn("Nobody, Viewer", regenerated)

    def test_code_added_above_a_route_does_not_change_its_row(self):
        before = reference.render(SURFACE, reference.collect(self.root, SURFACE))
        source = self.root / "src/Endpoints/WorkstationEndpoints.Items.cs"
        source.write_text("// a new comment\n\n" + ENDPOINTS, encoding="utf-8")
        self.assertEqual(before, reference.render(SURFACE, reference.collect(self.root, SURFACE)))
        self.assertIn("(../../src/Endpoints/WorkstationEndpoints.Items.cs)", before)

    def test_markers_must_be_present_once(self):
        with self.assertRaises(ValueError):
            reference.update_document("# no markers\n", "generated", SURFACE)

    def test_unknown_route_constant_fails_closed(self):
        self.write("src/Endpoints/WorkstationEndpoints.Items.cs", ENDPOINTS.replace("UiApiRoutes.ItemById", "UiApiRoutes.Missing"))
        with self.assertRaises(ValueError):
            reference.collect(self.root, SURFACE)

    def test_every_surface_is_registered_as_a_hybrid_generated_region(self):
        # Without this, maintained generation treats a refreshed table as an unauthorized edit
        # of hand-authored prose, restores the old document, and fails `regen --fix`.
        import json
        policy = json.loads((reference.REPOSITORY / "build/scripts/maintained-generation-outputs.json")
                            .read_text(encoding="utf-8"))
        for surface in reference.SURFACES:
            self.assertIn(
                [reference.begin_marker(surface), reference.end_marker(surface)],
                policy["hybrid_files"].get(surface.output, []),
                f"{surface.output} must register its generated marker pair under hybrid_files")

    def use_app_fixture(self, endpoints=APP_ENDPOINTS):
        self.write(reference.ROUTES_FILE, APP_ROUTES)
        self.write("src/Endpoints/ThingEndpoints.cs", endpoints)

    def test_app_registration_follows_extension_calls_groups_and_prefixes(self):
        self.use_app_fixture()
        routes = {item.name: item for item in reference.collect(self.root, APP_SURFACE)}

        # The route outside the declared prefix is dropped; both mapping styles are followed.
        self.assertEqual(set(routes), {"PostThing", "GetThing"})
        post, get = routes["PostThing"], routes["GetThing"]

        # Composed constants resolve and constraints are normalized.
        self.assertEqual(post.route, "/api/ledger/things/{thingId}/post")
        self.assertEqual(post.scopes, ("fund write tenant",))
        self.assertEqual(post.rate_limit, "mutation")
        self.assertEqual(post.refusals, (401, 403, 409))

        # Group-level tenant scope is inherited and route-level company scope is added.
        self.assertEqual(get.route, "/api/ledger/things/{thingId}")
        self.assertEqual(get.scopes, ("tenant", "company"))
        self.assertEqual(get.rate_limit, "")

        rendered = reference.render(APP_SURFACE, list(routes.values()))
        self.assertIn("| fund write tenant | `mutation` |", rendered)
        self.assertIn("| tenant + company | — |", rendered)
        self.assertIn("Only routes under `/api/ledger/things` are listed.", rendered)

    def test_a_declared_prefix_with_no_routes_fails_closed(self):
        self.use_app_fixture()
        surface = reference.Surface(
            key="things", title="Things", source_glob="src/Endpoints/*.cs",
            entry_method="MapThingEndpoints", output="docs/reference/things.md",
            route_prefixes=("/api/ledger/things", "/api/ledger/renamed"), inherited_scope="")
        with self.assertRaisesRegex(ValueError, "/api/ledger/renamed"):
            reference.collect(self.root, surface)

    def test_group_level_permissions_are_refused_rather_than_omitted(self):
        self.use_app_fixture(APP_ENDPOINTS.replace(
            "group.RequireWorkstationTenantScope();",
            "group.RequireWorkstationTenantScope();\n        group.RequirePermission(UserPermission.ManageUsers);"))
        with self.assertRaisesRegex(ValueError, "Group-level RequirePermission"):
            reference.collect(self.root, APP_SURFACE)

    def test_nonempty_group_prefix_resolves_literal_routes_relative_to_the_group(self):
        self.use_app_fixture(APP_ENDPOINTS
                             .replace('endpoints.MapGroup("")', 'endpoints.MapGroup("/api/ledger/things")')
                             .replace('group.MapGet(UiApiRoutes.LedgerThing,', 'group.MapGet("/{thingId:guid}",'))
        routes = {item.name: item for item in reference.collect(self.root, APP_SURFACE)}
        self.assertEqual(routes["GetThing"].route, "/api/ledger/things/{thingId}")

    def test_filters_chained_onto_map_group_are_inherited_or_refused(self):
        standalone = ('var group = endpoints.MapGroup("").WithTags("Things");\n'
                      '        group.RequireWorkstationTenantScope();')
        self.assertIn(standalone, APP_ENDPOINTS)
        self.use_app_fixture(APP_ENDPOINTS.replace(
            standalone, 'var group = endpoints.MapGroup("").WithTags("Things").RequireWorkstationTenantScope();'))
        routes = {item.name: item for item in reference.collect(self.root, APP_SURFACE)}
        self.assertEqual(routes["GetThing"].scopes, ("tenant", "company"))

        self.use_app_fixture(APP_ENDPOINTS.replace(
            standalone,
            'var group = endpoints.MapGroup("").RequirePermission(UserPermission.ManageUsers).RequireWorkstationTenantScope();'))
        with self.assertRaisesRegex(ValueError, "Group-level RequirePermission"):
            reference.collect(self.root, APP_SURFACE)

    def test_repository_surfaces_document_posting_close_and_provider_acquisition(self):
        surfaces = {surface.key: surface for surface in reference.SURFACES}
        self.assertEqual(set(surfaces), {"reconciliation", "posting-close", "provider-acquisition"})
        routes = {(item.method, item.route): item
                  for item in reference.collect(reference.REPOSITORY, surfaces["posting-close"])}
        lock = routes[("POST", "/api/ledger/close-management/period-lock")]
        self.assertIn("fund write tenant", lock.scopes)
        self.assertEqual(lock.rate_limit, "mutation")
        acquisition = {(item.method, item.route): item
                       for item in reference.collect(reference.REPOSITORY, surfaces["provider-acquisition"])}
        run = acquisition[("POST", "/api/backfill/run")]
        self.assertEqual(run.permissions, ("TriggerBackfill",))
        self.assertIn("tenant", run.scopes)

    def test_reconciliation_contract_follows_all_feature_mappings(self):
        surface = next(item for item in reference.SURFACES if item.key == "reconciliation")
        routes = reference.collect(reference.REPOSITORY, surface)
        # Compare the generated authorization coverage with the independently captured
        # runtime paths. Some reconciliation routes are outside the /reconciliation prefix.
        fixture = reference.REPOSITORY / "tests/fixtures/http/workstation-feature-routes.txt"
        runtime = {(parts[0], parts[1]) for line in fixture.read_text(encoding="utf-8").splitlines()
                   if "reconciliation" in (parts := line.split(" | "))[1].lower()}
        # Statement ingestion, margin and operations have separate entry points.
        documented = {(item.method, item.route) for item in routes}
        match_check = ("POST", "/api/workstation/reconciliation/break-queue/{breakId}/match-check")
        self.assertIn(match_check, documented)
        self.assertEqual(len(documented - {match_check}), 41)
        check = next(item for item in routes if (item.method, item.route) == match_check)
        self.assertEqual(surface.inherited_scope, "tenant")
        self.assertTrue(check.company_scope)
        self.assertEqual(check.mode, "any")
        self.assertEqual(check.rate_limit, "mutation")
        self.assertEqual(set(check.permissions), {"AdminMaintenance", "ManageDirectLending", "ModifySecurityMaster"})
        self.assertEqual(len(routes), len(documented))
        self.assertTrue(documented <= runtime, documented - runtime)

    def test_repository_reference_is_current(self):
        stdout, stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            code = reference.main(["--check"])
        self.assertEqual(code, 0, stderr.getvalue())


if __name__ == "__main__":
    unittest.main()
