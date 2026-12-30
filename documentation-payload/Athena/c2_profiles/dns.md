+++
title = "dns"
chapter = false
weight = 9
+++

## Summary

The Athena agent supports Mythic's `dns` C2 profile (`MythicC2Profiles/dns`) using `A`, `AAAA`, and `TXT` record types over a pure-BCL DNS wire codec and proto3 `DnsPacket` framing.

## Protocol Details

* Encodes Mythic's raw (non-Base64) `UUID + payload` bytes into `DnsPacket` chunks (`Action`, `AgentSessionID`, `MessageID`, `TotalChunks`, `CurrentChunk`, `Data`), matching `dns.proto`.
* Encodes outbound queries with lowercase RFC 4648 base32 (no padding), splitting labels to `<= max_subdomain_length` (`<= 63`) and keeping total FQDN length `<= max_query_length` (`<= 254`).
* Parses `A` (3 data bytes + 1 order byte, PKCS#7 padded), `AAAA` (15 data bytes + 1 order byte, PKCS#7 padded), and `TXT` (multi-string Base64) responses out of order.
* Supports `ReTransmit` restarts on both `AgentToServer` and `ServerToAgent` transfers, and aborts cleanly on `MessageLost`.
* Sends UDP queries with EDNS0 (4096-byte payload size) and automatically retries over TCP if the server replies with `TC=1` (truncated).

## Parameters

| Parameter | Description |
|---|---|
| `domains` | Array of authoritative C2 domains |
| `dns_server` | DNS server `host:port` (or IPv4/IPv6; defaults to `8.8.8.8:53`, blank discovers system DNS) |
| `record_type` | `A`, `AAAA`, or `TXT` |
| `domain_rotation` | `fail-over`, `round-robin`, or `random` |
| `failover_threshold` | Consecutive failures before rotating in `fail-over` mode (default `5`) |
| `max_query_length` | Maximum query length (`255` clamped to `254`) |
| `max_subdomain_length` | Maximum DNS label length (`64` clamped to `63`) |
| `callback_interval` | Beacon sleep interval in seconds |
| `callback_jitter` | Beacon jitter percentage |
| `killdate` | Agent kill date |
| `AESPSK` | Crypto type (`aes256_hmac` / `none`) |
