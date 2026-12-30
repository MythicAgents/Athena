+++
title = "httpx"
chapter = false
weight = 8
+++

## Summary

The Athena agent supports Mythic's community-driven `httpx` C2 profile (`MythicC2Profiles/httpx`), providing malleable HTTP/HTTPS requests, domain rotation, domain-specific headers, custom query parameters, and reversible message transforms.

## Supported Features

* **Config formats**: JSON or TOML uploaded via `raw_c2_config` (also accepts inline JSON/TOML strings in build tooling tests).
* **Message locations**: `body` (or empty), `query`, `cookie`, `header`.
* **Transforms**: `base64`, `base64url` (standard padded URL encoding matching Go's `base64.URLEncoding`), `prepend`, `append`, `xor`, `netbios`, `netbiosu`.
* **Domain rotation**: `fail-over` (switches after `failover_threshold` consecutive failures), `round-robin`, and `random`.
* **Domain-specific headers**: Overrides `client.headers` case-insensitively when matching the active callback domain.
* **Cookie handling**: Disables `HttpClientHandler.UseCookies` so manual `Cookie` headers carrying C2 data are transmitted verbatim.

## Parameters

| Parameter | Description |
|---|---|
| `raw_c2_config` | Mythic file ID (or JSON/TOML document) defining `name`, `get`, and/or `post` variations |
| `callback_domains` | Array of callback base URLs (e.g. `https://c2.example:443`) |
| `domain_rotation` | `fail-over`, `round-robin`, or `random` |
| `failover_threshold` | Consecutive failures before rotating in `fail-over` mode (default `5`) |
| `proxy_host` / `proxy_port` / `proxy_user` / `proxy_pass` | Optional HTTP proxy configuration |
| `callback_interval` | Beacon sleep interval in seconds |
| `callback_jitter` | Beacon jitter percentage |
| `killdate` | Agent kill date |
| `AESPSK` | Crypto type (`aes256_hmac` / `none`) |

## Notes

* Pure `get_tasking` polls use the `get` variation when configured, automatically upgrading to `post` if a non-body `get` payload exceeds 2000 bytes. `checkin` and outbound task responses prefer `post`.
* `xor` transforms require a non-empty `value`.
