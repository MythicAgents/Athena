+++
title = "tcp"
chapter = false
weight = 10
+++

## Summary

The Athena agent supports Mythic's P2P `tcp` C2 profile (`MythicC2Profiles/tcp`) as a bind-only TCP listener on Windows, Linux, and macOS. Peer agents connect to it using the `tcp` / `tcp-link` command plugin.

## Wire Format

Each message is a standard Base64 Mythic frame (`Base64(36-byte ASCII UUID + payload)`) split into chunked frames preceded by a 12-byte big-endian header:

| Field | Size | Description |
|---|---|---|
| `framedSize` | 4 bytes (`uint32` BE) | `chunkLength + 8` |
| `totalChunks` | 4 bytes (`uint32` BE) | Total number of chunks (`>= 1`) |
| `currentChunk` | 4 bytes (`uint32` BE) | Zero-based chunk index |
| `payload` | variable | Raw UTF-8/ASCII bytes of the chunk |

## Parameters

| Parameter | Description |
|---|---|
| `port` | TCP port for the agent to bind to (default `40000`) |
| `localhost_only` | When `true`, bind to `127.0.0.1` instead of `0.0.0.0` (default `false`) |
| `killdate` | Agent kill date |
| `AESPSK` | Crypto type (`aes256_hmac` / `none`) |

## Re-linking

If a parent agent disconnects after the child has checked in, the child stays listening on its configured port. When a new parent connects, the child immediately sends a valid Mythic frame so the new parent extracts its callback UUID and registers the new P2P edge.
