+++
title = "tcp"
chapter = false
weight = 100
+++

## Summary

Manage cross-platform peer-to-peer links to Athena agents using the `tcp` C2 profile. Prefer the dedicated commands (`tcp-link`, `tcp-unlink`, `tcp-list`), which dispatch directly to the `tcp` plugin.

### Supported OS

Windows, Linux, macOS

## Commands

### `tcp-link`
```
tcp-link {"hostname": "10.0.0.5", "port": 40000}
```
Connects to a listening TCP peer agent, forwards its initial `checkin` or `get_tasking` frame as a Mythic delegate message, and emits an `add` edge. Also supports Mythic's `ConnectionInfo` modal (`Mythic Link` group).

### `tcp-unlink`
```
tcp-unlink
tcp-unlink {"hostname": "10.0.0.5", "port": 40000}
tcp-unlink {"link_id": "<link_id or callback_uuid>"}
```
Disconnects the matching peer link and emits a `remove` edge. Also supports Mythic's `LinkInfo` modal (`Link Info` group).

### `tcp-list`
```
tcp-list
```
Lists active TCP peer links with `link_id`, `hostname`, `port`, `linked_agent_id`, and `connected`.

### Parent `tcp` Command
```
tcp {"action": "link", "hostname": "10.0.0.5", "port": 40000}
tcp {"action": "unlink", "link_id": "<id>"}
tcp {"action": "list"}
```
