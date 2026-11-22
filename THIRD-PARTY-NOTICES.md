# Third-party components

Clipper2 2.0.0 by Angus Johnson — polygon clipping, offsetting and
Minkowski sums. License: Boost Software License 1.0 (BSL-1.0).

Source: https://github.com/AngusJohnson/Clipper2
NuGet: https://www.nuget.org/packages/Clipper2/2.0.0

The exact package license is included as Clipper2-LICENSE.txt in each
published v0.1.4 preview directory. Clipper2 is used only for polygonal
candidate generation and collision prefiltering. The original CAD arcs and
circular primitives are preserved for final DXF generation, independently
checked by the Consysto geometry validator.

ModelContextProtocol 2.4.0 and ModelContextProtocol.Core 2.4.0 by the
Model Context Protocol project (Series of LF Projects, LLC) - MCP server
SDK used only by the separate local read-only bridge process.
License: Apache License 2.0 (Apache-2.0).

Source: https://github.com/modelcontextprotocol/csharp-sdk
NuGet: https://www.nuget.org/packages/ModelContextProtocol/2.4.0

Microsoft.Extensions.Hosting 10.0.11 and its Microsoft.Extensions.*
dependencies by Microsoft Corporation - dependency injection and hosting
for the bridge process. License: MIT.

Source: https://github.com/dotnet/runtime
NuGet: https://www.nuget.org/packages/Microsoft.Extensions.Hosting/10.0.11

Neither package is linked into the desktop application or into
manufacturing geometry; both are used by Consysto.Nesting.Mcp only.
