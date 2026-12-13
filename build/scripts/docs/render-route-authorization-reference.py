#!/usr/bin/env python3
"""Render a source-derived authorization and refusal table for one workstation API family.

The general HTTP declaration reference (``render-endpoint-reference.py``) covers literal
routes and deliberately makes no authorization claim. High-consequence families such as
reconciliation register their routes through ``UiApiRoutes`` constants and gate them with
``RequireAnyPermission`` / ``RequirePermission`` / ``RequireAllPermissions`` declarations.
Hand-written permission tables for those routes drift quietly, so this script derives one:

* It starts from the live registration method (for reconciliation,
  ``MapReconciliationRecordEndpoints``) and follows calls to other mapping methods that
  receive the same ``RouteGroupBuilder``. A mapping method nobody calls is never listed, so
  an unreachable duplicate registration cannot leak into the table.
* For each ``group.Map<Verb>(...)`` it records the method, the resolved ``UiApiRoutes``
  path, the endpoint name, the declared permissions, the built-in roles whose fixed
  permission sets satisfy that declaration (parsed from ``RolePermissions.cs``), the
  declared ``.Produces*`` status codes, and refusal status codes visible in the handler
  body or in a same-class helper the handler calls directly.

It is a lexical source reference. It does not prove a host registers the route or that a
filter enforces it; the endpoint authorization tests own enforcement evidence.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass, field
from pathlib import Path
import re
import sys


REPOSITORY = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPOSITORY))

from tools.schema_control.contracts import (  # noqa: E402
    _matching_pairs,
    _split_top_level,
    _string_literal_value,
    _tokenize,
)


ROUTES_FILE = "src/Meridian.Contracts/Api/UiApiRoutes.cs"
ROLE_FILE = "src/Meridian.Identity/Contracts/Auth/RolePermissions.cs"
ROUTE_CONST_RE = re.compile(r'public\s+const\s+string\s+(\w+)\s*=\s*"([^"]*)"\s*;')
METHODS = {f"Map{verb.title()}": verb for verb in ("GET", "POST", "PUT", "DELETE", "PATCH")}
PERMISSION_DECLARATIONS = {
    "RequirePermission": "all",
    "RequireAllPermissions": "all",
    "RequireAnyPermission": "any",
}
# Refusal factories whose HTTP status is fixed by the factory itself.
REFUSAL_FACTORIES = {
    ("Results", "BadRequest"): 400,
    ("Results", "ValidationProblem"): 400,
    ("TypedResults", "BadRequest"): 400,
    ("Results", "Unauthorized"): 401,
    ("TypedResults", "Unauthorized"): 401,
    ("ApiProblemDetails", "Unauthorized"): 401,
    ("EndpointHelpers", "Forbidden"): 403,
    ("ApiProblemDetails", "Forbidden"): 403,
    ("Results", "Forbid"): 403,
    ("Results", "NotFound"): 404,
    ("TypedResults", "NotFound"): 404,
    ("ApiProblemDetails", "NotFound"): 404,
    ("Results", "Conflict"): 409,
    ("TypedResults", "Conflict"): 409,
    ("ApiProblemDetails", "Conflict"): 409,
    ("Results", "UnprocessableEntity"): 422,
}
STATUS_CONSTANT_RE = re.compile(r"^Status(\d{3})")


@dataclass(frozen=True)
class Surface:
    """One documented API family: where registration starts and where the table lives."""

    key: str
    title: str
    source_glob: str
    entry_method: str
    output: str


SURFACES = (
    Surface(
        key="reconciliation",
        title="Reconciliation",
        source_glob="src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints*.cs",
        entry_method="MapReconciliationRecordEndpoints",
        output="docs/reference/reconciliation-api-authorization.md",
    ),
)


@dataclass
class RouteAuthorization:
    method: str
    route: str
    name: str
    mode: str
    permissions: tuple[str, ...]
    roles: tuple[str, ...]
    declared: tuple[str, ...]
    refusals: tuple[int, ...]
    company_scope: bool
    source: str
    line: int
    helpers: tuple[str, ...] = field(default_factory=tuple)


# --------------------------------------------------------------------------- roles


class _PermissionSet:
    """A set of permission names, or the complement of one (for ``~(...)``)."""

    def __init__(self, names: frozenset[str], complement: bool = False):
        self.names = names
        self.complement = complement

    def union(self, other: "_PermissionSet") -> "_PermissionSet":
        if not self.complement and not other.complement:
            return _PermissionSet(self.names | other.names)
        if self.complement and other.complement:
            return _PermissionSet(self.names & other.names, True)
        positive, negative = (self, other) if not self.complement else (other, self)
        return _PermissionSet(negative.names - positive.names, True)

    def intersect(self, other: "_PermissionSet") -> "_PermissionSet":
        if not self.complement and not other.complement:
            return _PermissionSet(self.names & other.names)
        if self.complement and other.complement:
            return _PermissionSet(self.names | other.names, True)
        positive, negative = (self, other) if not self.complement else (other, self)
        return _PermissionSet(positive.names - negative.names)

    def invert(self) -> "_PermissionSet":
        return _PermissionSet(self.names, not self.complement)


def _evaluate(tokens, constants: dict[str, _PermissionSet]) -> _PermissionSet:
    """Evaluate ``|``, ``&``, ``~`` and parentheses over permission names and named sets."""
    position = 0

    def peek():
        return tokens[position].text if position < len(tokens) else None

    def factor():
        nonlocal position
        text = peek()
        if text == "~":
            position += 1
            return factor().invert()
        if text == "(":
            position += 1
            value = expression()
            if peek() != ")":
                raise ValueError("Unbalanced permission expression")
            position += 1
            return value
        if text == "UserPermission" and position + 2 < len(tokens) and tokens[position + 1].text == ".":
            name = tokens[position + 2].text
            position += 3
            return _PermissionSet(frozenset() if name == "None" else frozenset({name}))
        if text in constants:
            position += 1
            return constants[text]
        raise ValueError(f"Unsupported permission expression token: {text!r}")

    def term():
        nonlocal position
        value = factor()
        while peek() == "&":
            position += 1
            value = value.intersect(factor())
        return value

    def expression():
        nonlocal position
        value = term()
        while peek() == "|":
            position += 1
            value = value.union(term())
        return value

    result = expression()
    if position != len(tokens):
        raise ValueError("Trailing tokens in permission expression")
    return result


def _method_body(tokens, pairs, name: str):
    for index, token in enumerate(tokens[:-1]):
        if token.text == name and tokens[index + 1].text == "(" and index + 1 in pairs:
            close = pairs[index + 1]
            cursor = close + 1
            if cursor < len(tokens) and tokens[cursor].text == "=>":
                end = cursor
                while end < len(tokens) and tokens[end].text != ";":
                    end += 1
                return tokens[cursor + 1:end]
            if cursor < len(tokens) and tokens[cursor].text == "{" and cursor in pairs:
                return tokens[cursor + 1:pairs[cursor]]
    raise ValueError(f"Method not found in role source: {name}")


def _switch_arms(body):
    """Yield ``(roles, expression_tokens)`` for ``UserRole.A or UserRole.B => expr`` arms."""
    pairs = _matching_pairs(body)
    start = next(n for n, token in enumerate(body) if token.text == "switch")
    opening = start + 1
    for arm in _split_top_level(body[opening + 1:pairs[opening]], ","):
        arrow = next((n for n, token in enumerate(arm) if token.text == "=>"), None)
        if arrow is None:
            continue
        pattern, expression = arm[:arrow], arm[arrow + 1:]
        roles = [pattern[n + 2].text for n, token in enumerate(pattern[:-2])
                 if token.text == "UserRole" and pattern[n + 1].text == "."]
        yield roles, expression


def load_role_permissions(root: Path) -> dict[str, frozenset[str]]:
    """Built-in role -> permission names, from the const sets and ``For``'s two switches."""
    tokens = _tokenize((root / ROLE_FILE).read_text(encoding="utf-8"))
    pairs = _matching_pairs(tokens)
    constants: dict[str, _PermissionSet] = {}
    for index, token in enumerate(tokens[:-4]):
        if token.text == "const" and tokens[index + 1].text == "UserPermission" and tokens[index + 3].text == "=":
            end = index + 4
            while tokens[end].text != ";":
                end += 1
            constants[tokens[index + 2].text] = _evaluate(tokens[index + 4:end], constants)

    roles: dict[str, frozenset[str]] = {}
    for method in ("For", "ObservationPermissionsFor"):
        for names, expression in _switch_arms(_method_body(tokens, pairs, method)):
            # For's arms end with ")" before "| ObservationPermissionsFor(role)"; the parenthesized
            # switch is split separately, so each arm expression is a plain permission expression.
            value = _evaluate(expression, constants)
            if value.complement:
                raise ValueError(f"Role set for {names} is unbounded")
            for name in names:
                roles[name] = roles.get(name, frozenset()) | value.names
    if not roles:
        raise ValueError("No built-in roles parsed from RolePermissions.cs")
    return roles


def satisfying_roles(roles: dict[str, frozenset[str]], mode: str, permissions: tuple[str, ...]) -> tuple[str, ...]:
    if not permissions:
        return ()
    required = set(permissions)
    if mode == "any":
        return tuple(sorted(role for role, granted in roles.items() if granted & required))
    return tuple(sorted(role for role, granted in roles.items() if required <= granted))


# ------------------------------------------------------------------------- routes


def load_route_constants(root: Path) -> dict[str, str]:
    return dict(ROUTE_CONST_RE.findall((root / ROUTES_FILE).read_text(encoding="utf-8")))


@dataclass
class _Method:
    name: str
    source: str
    tokens: list
    pairs: dict
    body_start: int
    body_end: int
    group_parameter: str | None
    returns_result: bool


def _collect_methods(root: Path, pattern: str) -> dict[str, _Method]:
    methods: dict[str, _Method] = {}
    for path in sorted(root.glob(pattern)):
        tokens = _tokenize(path.read_text(encoding="utf-8"))
        pairs = _matching_pairs(tokens)
        for index, token in enumerate(tokens[:-1]):
            if token.kind != "identifier" or tokens[index + 1].text != "(" or index + 1 not in pairs:
                continue
            close = pairs[index + 1]
            if close + 1 >= len(tokens) or tokens[close + 1].text != "{":
                continue
            # A definition is preceded by its return type; calls and control keywords are not.
            previous = tokens[index - 1].text if index else ""
            if previous in {".", "new", "return", "await", "=", "(", ",", "=>"} or token.text in {"if", "while", "for", "foreach", "switch", "using", "lock", "catch"}:
                continue
            group_parameter = None
            for parameter in _split_top_level(tokens[index + 2:close], ","):
                if any(value.text == "RouteGroupBuilder" for value in parameter):
                    group_parameter = parameter[-1].text
            header = " ".join(value.text for value in tokens[max(0, index - 6):index])
            methods.setdefault(token.text, _Method(
                name=token.text,
                source=path.relative_to(root).as_posix(),
                tokens=tokens,
                pairs=pairs,
                body_start=close + 2,
                body_end=pairs[close + 1],
                group_parameter=group_parameter,
                returns_result="IResult" in header,
            ))
    return methods


def _status_codes(tokens) -> set[int]:
    codes = set()
    for index, token in enumerate(tokens[:-2]):
        if tokens[index + 1].text == "." and (token.text, tokens[index + 2].text) in REFUSAL_FACTORIES:
            codes.add(REFUSAL_FACTORIES[(token.text, tokens[index + 2].text)])
        match = STATUS_CONSTANT_RE.match(token.text)
        if match and index and tokens[index - 1].text == ".":
            codes.add(int(match.group(1)))
    return codes


def _declared_statuses(chain) -> tuple[str, ...]:
    pairs = _matching_pairs(chain)
    declared = []
    for index, token in enumerate(chain):
        if token.text not in {"Produces", "ProducesProblem", "ProducesValidationProblem"}:
            continue
        cursor = index + 1
        type_name = ""
        if cursor < len(chain) and chain[cursor].text == "<":
            depth, start = 1, cursor + 1
            cursor += 1
            while cursor < len(chain) and depth:
                depth += (chain[cursor].text == "<") - (chain[cursor].text == ">")
                cursor += 1
            type_name = "".join(value.text for value in chain[start:cursor - 1])
        if cursor >= len(chain) or chain[cursor].text != "(" or cursor not in pairs:
            continue
        arguments = chain[cursor + 1:pairs[cursor]]
        status = ""
        for value in arguments:
            match = STATUS_CONSTANT_RE.match(value.text)
            if value.text.isdigit():
                status = value.text
                break
            if match:
                status = match.group(1)
                break
        if not status:
            status = "400" if token.text == "ProducesValidationProblem" else "200"
        declared.append(f"{status} {type_name}".strip())
    return tuple(dict.fromkeys(declared))


def _resolve_route(argument, constants: dict[str, str], group_prefix: str) -> str:
    route = ""
    for index, token in enumerate(argument):
        if token.text == "UiApiRoutes" and index + 2 < len(argument):
            name = argument[index + 2].text
            if name not in constants:
                raise ValueError(f"Unknown UiApiRoutes constant: {name}")
            route += constants[name]
        elif token.kind == "string":
            value = _string_literal_value(token.text)
            if value is None:
                raise ValueError(f"Unsupported route literal: {token.text}")
            route += value if route or value.startswith("/api/") else group_prefix.rstrip("/") + "/" + value.lstrip("/")
    if not route:
        raise ValueError("Route argument has neither a UiApiRoutes constant nor a literal")
    return re.sub(r"\{(\w+):[^}]+\}", r"{\1}", route)


def collect(root: Path, surface: Surface, group_prefix: str = "/api/workstation") -> list[RouteAuthorization]:
    constants = load_route_constants(root)
    roles = load_role_permissions(root)
    methods = _collect_methods(root, surface.source_glob)
    if surface.entry_method not in methods:
        raise ValueError(f"Entry mapping method not found: {surface.entry_method}")

    result: list[RouteAuthorization] = []
    visited: set[str] = set()

    def walk(method: _Method):
        if method.name in visited:
            return
        visited.add(method.name)
        tokens, pairs = method.tokens, method.pairs
        index = method.body_start
        while index < method.body_end:
            token = tokens[index]
            following = tokens[index + 1].text if index + 1 < len(tokens) else ""
            # Nested mapping method that receives the same group.
            if (token.text in methods and following == "(" and index + 1 in pairs
                    and (not index or tokens[index - 1].text != ".")
                    and methods[token.text].group_parameter is not None
                    and methods[token.text].name != method.name):
                arguments = _split_top_level(tokens[index + 2:pairs[index + 1]], ",")
                if any(len(argument) == 1 and argument[0].text == method.group_parameter for argument in arguments):
                    walk(methods[token.text])
                    index = pairs[index + 1] + 1
                    continue
            if (token.text in METHODS and following == "(" and index + 1 in pairs and index >= 2
                    and tokens[index - 1].text == "." and tokens[index - 2].text == method.group_parameter):
                result.append(_route(method, index, constants, roles, methods, group_prefix))
                index = pairs[index + 1] + 1
                continue
            index += 1

    walk(methods[surface.entry_method])
    if not result:
        raise ValueError(f"No routes found from {surface.entry_method}")
    return result


def _route(method: _Method, index: int, constants, roles, methods, group_prefix) -> RouteAuthorization:
    tokens, pairs = method.tokens, method.pairs
    opening = index + 1
    closing = pairs[opening]
    arguments = _split_top_level(tokens[opening + 1:closing], ",")
    route = _resolve_route(_unwrap_subroute(arguments[0]), constants, group_prefix)
    handler = [token for argument in arguments[1:] for token in argument]

    end = closing + 1
    while end < len(tokens) and tokens[end].text != ";":
        end = pairs[end] + 1 if tokens[end].text in {"(", "[", "{"} and end in pairs else end + 1
    chain = tokens[closing + 1:end]

    name = ""
    mode = ""
    permissions: list[str] = []
    for n, token in enumerate(chain[:-1]):
        if token.text == "WithName" and chain[n + 1].text == "(":
            name = _string_literal_value(chain[n + 2].text) or ""
        if token.text in PERMISSION_DECLARATIONS and chain[n + 1].text == "(":
            mode = PERMISSION_DECLARATIONS[token.text]
            chain_pairs = _matching_pairs(chain)
            for argument in _split_top_level(chain[n + 2:chain_pairs[n + 1]], ","):
                if len(argument) == 3 and argument[0].text == "UserPermission":
                    permissions.append(argument[2].text)

    refusals = _status_codes(handler)
    helpers = []
    for n, token in enumerate(handler[:-1]):
        target = methods.get(token.text)
        if (target is not None and target.returns_result and handler[n + 1].text == "("
                and (not n or handler[n - 1].text != ".")):
            helpers.append(token.text)
            refusals |= _status_codes(target.tokens[target.body_start:target.body_end])
    # Declared authorization filters refuse before the handler runs.
    if permissions:
        refusals |= {401, 403}
    company_scope = any(token.text == "RequireWorkstationTenantCompanyScope" for token in chain)
    return RouteAuthorization(
        method=METHODS[tokens[index].text],
        route=route,
        name=name,
        mode=mode,
        permissions=tuple(permissions),
        roles=satisfying_roles(roles, mode, tuple(permissions)),
        declared=_declared_statuses(chain),
        refusals=tuple(sorted(code for code in refusals if code >= 400)),
        company_scope=company_scope,
        source=method.source,
        line=tokens[index].line,
        helpers=tuple(dict.fromkeys(helpers)),
    )


def _unwrap_subroute(argument):
    """``WorkstationSubroute(UiApiRoutes.X) + "/bulk"`` -> ``UiApiRoutes.X + "/bulk"``."""
    return [token for token in argument if token.text not in {"WorkstationSubroute", "(", ")", "+"}]


# ------------------------------------------------------------------------- render


def begin_marker(surface: Surface) -> str:
    return f"<!-- BEGIN GENERATED ROUTE AUTHORIZATION: {surface.key} -->"


def end_marker(surface: Surface) -> str:
    return f"<!-- END GENERATED ROUTE AUTHORIZATION: {surface.key} -->"


def _code(value: str) -> str:
    return "`" + value.replace("|", "&#124;") + "`"


def render(surface: Surface, routes: list[RouteAuthorization]) -> str:
    sources = sorted({item.source for item in routes})
    lines = [
        begin_marker(surface),
        "",
        f"Generated by `python3 build/scripts/docs/render-route-authorization-reference.py`; verify with `--check`. "
        f"Do not edit between the markers. Registration starts at `{surface.entry_method}`.",
        "",
        f"**{len(routes)} routes** from {', '.join(_code(Path(source).name) for source in sources)}.",
        "",
        "| Method | Route | Endpoint name | Declared permission | Built-in roles that pass | Company scope | Declared responses | Refusals in source |",
        "| --- | --- | --- | --- | --- | --- | --- | --- |",
    ]
    for item in routes:
        if item.permissions:
            joiner = " or " if item.mode == "any" else " and "
            permission = joiner.join(_code(value) for value in item.permissions)
        else:
            permission = "none declared"
        roles = ", ".join(item.roles) if item.roles else "—"
        declared = ", ".join(item.declared) or "—"
        refusals = ", ".join(str(code) for code in item.refusals) or "—"
        if item.helpers:
            refusals += " (via " + ", ".join(_code(helper) for helper in item.helpers) + ")"
        link = f"[{item.name or 'unnamed'}](../../{item.source}#L{item.line})"
        lines.append(
            f"| {item.method} | {_code(item.route)} | {link} | {permission} | {roles} | "
            f"{'tenant + company' if item.company_scope else 'tenant'} | {declared} | {refusals} |")
    lines.extend(["", end_marker(surface)])
    return "\n".join(lines)


def update_document(existing: str, generated: str, surface: Surface) -> str:
    begin, end = begin_marker(surface), end_marker(surface)
    if existing.count(begin) != 1 or existing.count(end) != 1:
        raise ValueError(f"{surface.output} must contain exactly one pair of {surface.key} markers")
    start, stop = existing.index(begin), existing.index(end)
    if stop < start:
        raise ValueError(f"{surface.key} markers are reversed in {surface.output}")
    return existing[:start] + generated + existing[stop + len(end):]


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--root", type=Path, default=REPOSITORY)
    parser.add_argument("--check", action="store_true", help="Reject stale output without writing")
    args = parser.parse_args(argv)
    root = args.root.resolve()
    stale = 0
    try:
        for surface in SURFACES:
            output = root / surface.output
            existing = output.read_text(encoding="utf-8")
            routes = collect(root, surface)
            updated = update_document(existing, render(surface, routes), surface)
            if args.check:
                if updated != existing:
                    print(f"Stale route authorization reference: {surface.output}", file=sys.stderr)
                    stale += 1
                else:
                    print(f"Route authorization reference current: {surface.key} ({len(routes)} routes)")
            elif updated != existing:
                output.write_text(updated, encoding="utf-8")
                print(f"Rendered {len(routes)} {surface.key} routes to {surface.output}")
            else:
                print(f"Route authorization reference unchanged: {surface.key} ({len(routes)} routes)")
    except (OSError, ValueError) as exc:
        print(f"Error: {exc}", file=sys.stderr)
        return 1
    return 1 if stale else 0


if __name__ == "__main__":
    raise SystemExit(main())
