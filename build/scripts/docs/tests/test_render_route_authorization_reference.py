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

    def test_repository_reference_is_current(self):
        stdout, stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            code = reference.main(["--check"])
        self.assertEqual(code, 0, stderr.getvalue())


if __name__ == "__main__":
    unittest.main()
