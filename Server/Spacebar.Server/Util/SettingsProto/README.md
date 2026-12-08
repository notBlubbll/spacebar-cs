# Private user settings protobufs

`Schemas/` contains the unmodified `discord_protos/discord_users/v1` schemas from **discord-protos 1.2.427**, the version locked by `spacebarchat/server@fb69198a`. Its MIT license is in `Schemas/LICENSE`. Grpc.Tools generates C# messages during build; Google.Protobuf is the only runtime serialization dependency (see `Google.Protobuf.LICENSE`).

`SettingsProtoEndpoints.PreloadedFromStorage(json)` converts a non-null `dbo.user_settings_protos.user_settings` value into `Base64` and `Json` for Gateway READY. A missing row or SQL NULL means Identify omits both fields. HTTP GET instead returns a present, empty versions message (`CgA=`) without creating a row. PATCH stores both upstream JSON formats: protobuf JSON for `user_settings`, and decimal-string int64s, numeric enums and explicit scalar defaults for `frecency_settings`.

Reference comparison: `python SettingsProto/Tests/verify.py <published Spacebar.Server.dll> <pinned built TS checkout>` (from `Server/Spacebar.Server`; prerequisites in `Gateway/tests/gateway_smoke.py`). The oracle loads the actual pinned Express handlers, ORM serialization and `discord-protos` from that checkout. No JS is called or shipped by the endpoints. Malformed client protobufs are intentionally rejected with HTTP 400 rather than surfacing a codec exception as HTTP 500.
