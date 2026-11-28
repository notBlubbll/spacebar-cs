# Sources

This port adapts [Spacebar Server](https://github.com/spacebarchat/server/tree/fb69198aa297df1a01f4a6a50ff2d10e62523b85) and [Spacebar Server C#](https://github.com/spacebarchat/server-cs/tree/d75224a33f49753563666121bb2b527acacb8c27), by Spacebar and its contributors. See [COPYING](COPYING) for the GNU Affero General Public License. Preserve upstream notices when redistributing modified source. See the respective upstreams for additional notices on individual files and assets.

The HTML, logo, OpenAPI and schema assets in `Protocol/Assets` are from the pinned TypeScript revision. The OpenAPI file is the **reference contract**, not a claim that each operation has been implemented or compatibility-tested. The API version middleware adapts the early C# `Spacebar.Util/Rewrites/ApiVersionRewriteRule.cs` to the versions actually registered by TypeScript `src/api/Server.ts`.
