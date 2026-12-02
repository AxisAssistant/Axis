# Plugin permission design proposal

**Status: proposed design; implementation has not started.** The existing permission contract and platform launchers remain unchanged. Plugins continue to run with no direct user-file or network access, and plugin starts continue to require confirmation.

## Goals

- Keep MCP as the plugin transport. Tool names, descriptions, input schemas, and call results come from the MCP server without an Axis-authored duplicate schema.
- Keep risk decisions in Axis and the user's saved policy. An MCP annotation may only make a tool require stricter approval; it cannot lower the Axis classification.
- Require confirmation for every call to a tool without a saved Axis classification.
- Keep the manifest limited to launch configuration. Store tool policy and any user-approved resource limits in Axis's local plugin catalog, keyed by plugin identity and MCP tool name.
- Preserve the invariant that every operation on the user's machine passes through `ITool` and `ExecutionGateway`.

## Do not grant plugins direct resource access

Giving a plugin an OS file or network capability would let its code perform those operations without `ExecutionGateway`. That is incompatible with the invariant above, even if the OS capability were limited to one folder or host. Therefore, Windows AppContainer and macOS App Sandbox must continue to deny direct user-file and network access.

Typed resource limits are useful only for operations Axis brokers. The proposed broker request is typed and allowlisted, for example:

- File read: a canonical path within a user-approved root, with read-only access.
- File write: a canonical path within a separately approved root, with explicit create/overwrite behavior.
- Network request: an HTTPS destination with a normalized host and port, plus an explicit HTTP method and bounded request/response sizes.

The broker resolves the request to an Axis-owned `ITool`, validates it, applies the user's tool classification, and invokes it through `ExecutionGateway`. It returns only the bounded result to the plugin. If no brokered operation implements a requested resource type, the request is denied; it must never fall back to direct OS access.

## User policy and approval

Axis-owned policy is stored separately from the plugin manifest and is keyed by the installed plugin identity and exact MCP tool name. A policy entry records the user's risk classification, whether each call needs confirmation, and optional typed limits for brokered resources. Plugin-provided names and schemas remain dynamic MCP data; they are not trusted as permission grants.

Installing a plugin or changing its saved policy requires confirmation while the OS boundary does not mediate all relevant access. Starting a plugin requires confirmation each session. A tool without a saved classification requires confirmation on every call. Any brokered resource request outside the user's saved typed limit is denied before dispatch; it cannot be approved by a plugin or model response.

Approvals should identify the plugin, exact tool, action, and resource in user-readable terms. A one-time approval applies only to the current invocation. Persistent policy changes are explicit user actions, are saved in Axis's local catalog, and are never inferred from MCP annotations or plugin declarations.

## Resource types and matching rules

The first brokered resource types should be intentionally small:

| Resource | User limit | Matching and enforcement |
| --- | --- | --- |
| File read | One or more user-selected roots | Canonicalize at dispatch, reject symlinks/reparse points and non-regular files, enforce root containment after opening, and cap bytes. |
| File write | One or more user-selected roots and create/overwrite mode | Use a dedicated Axis write tool; canonicalize and revalidate the opened parent and target; do not provide a writable directory handle to the plugin. |
| HTTPS request | Exact hostnames, optional ports, and methods | Normalize IDNA hostnames, resolve and pin validated public addresses, reject local/private/link-local destinations and redirects outside the grant, and bound request and response sizes. |

File and network limits are different types and are never compared as strings. Wildcard hosts, arbitrary paths, shell expansion, and implicit `any` targets are not grantable. Unknown or malformed resource types fail closed.

## Required implementation sequence

1. Keep this design proposed until the user approves the scope and interaction model.
2. In a separate permission-system change, add typed resource and access-mode contracts to the protected security layer, with explicit compatibility rules and denial tests. Do not repurpose the legacy string `Target` or infer a type from MCP argument names.
3. Add a narrow broker contract in shared Core and implement broker calls as Axis-owned tools registered with the gateway. An external plugin must opt into that broker API; arbitrary MCP tools are not transparently rewritten into file or network operations.
4. Persist user policy separately from launch manifests, require confirmation on install/start until each platform mediation path is proven, and add migration behavior that treats old or incomplete entries as unclassified.
5. Add platform tests proving plugins cannot access resources directly, approved broker operations pass through the gateway, and mismatched resource types, paths, hosts, redirects, and methods are denied.

## Platform boundary

Windows AppContainer's current no-capability profile remains the baseline. Do not grant the broad `internetClient` capability as a substitute for host-specific policy. macOS App Sandbox keeps its current strict entitlement allowlist; do not add broad outgoing-network or user-file entitlements as a substitute for typed broker policy. The first implementation should use Axis-mediated tools on both platforms and preserve the existing loopback-only restriction for the local model and SearXNG.

The proposed design does not promise that arbitrary third-party MCP servers can use local files or the network. Such servers remain isolated and fail when they attempt direct access; resource access requires support for Axis's authenticated broker contract.
