+++
title = "folder-triage"
chapter = false
weight = 10
hidden = false
+++

## Summary
Local folder and SMB share file and effective-permission auditor for Windows. Scans operator-supplied local directories, drive roots, or UNC share paths using effective DACL evaluation, Snaffler-compatible classification rules, SCCM ContentLib resolution, and X.509 private key inspection without LDAP queries or `NetShareEnum`.

- Needs Admin: False
- Version: 1
- Author: @checkymander

### Arguments

#### targets

- Description: Array of local folders, drive roots, or UNC share paths to scan (`Default` group). On the CLI, pass space-separated or comma-separated paths; quote paths with spaces or literal commas so they remain intact. In the Mythic modal, supply each target as an array item.
- Required Value: True
- Default Value:

#### inputlist

- Description: Newline-separated file of folder or share paths with `#` comments allowed (`TargetList` group)
- Required Value: True
- Default Value:

#### roots_only

- Description: Report target folder/share reachability and R/W/M permissions without walking files (`-roots-only`)
- Required Value: False
- Default Value: False

#### denied

- Description: Also emit unreachable or denied target entries (`Gray` / `Denied`)
- Required Value: False
- Default Value: False

#### interest

- Description: Minimum triage severity (`0`=Green+, `1`=Yellow+, `2`=Red+, `3`=Black)
- Required Value: False
- Default Value: 0

#### max_grep_size

- Description: Maximum file size in bytes to read for content rules
- Required Value: False
- Default Value: 1000000

#### context

- Description: Context characters captured around content matches
- Required Value: False
- Default Value: 200

#### threads

- Description: Concurrent directory worker count (`1`..`64`)
- Required Value: False
- Default Value: 8

#### timeout

- Description: Optional timeout in seconds (`0` = no timeout)
- Required Value: False
- Default Value: 0

#### rules_file

- Description: Optional JSON rule array or catalog file overriding the host default rules for this task (sent in memory via Mythic)
- Required Value: False
- Default Value:

## Usage

```
folder-triage C:\Users -interest 2 -threads 8
folder-triage "C:\Program Files" "C:\Shares\Legal, Tax" \\dc01\SYSVOL -roots-only -denied
folder-triage \\dc01\SYSVOL,\\fs01\Finance -roots-only -denied
folder-triage \\fs01\Finance -interest 2 -threads 16 -timeout 120
```

Using the Mythic modal, select the `TargetList` group to supply a target list file, or attach a custom JSON rules file via `rules_file`.

## MITRE ATT&CK Mapping

- T1083 (File and Directory Discovery)
- T1135 (Network Share Discovery)
- T1552.001 (Credentials In Files)

## OPSEC Notes

- Performs no LDAP queries and no `NetShareEnum` RPC calls; only touches operator-specified target paths.
- Target lists and custom rule files are delivered purely in memory over C2 using Athena's chunked Mythic file transfer (`IFilePlugin` / `file_id`, no target-disk input or output files).
- Evaluates effective permissions against the active thread token (`WindowsIdentity.GetCurrent()`), supporting impersonated tokens.
- Skips descendant NTFS reparse points/junctions during directory traversal to avoid double-walking or looping through Windows compatibility junctions.
- Loads PKCS#12 certificates using `X509KeyStorageFlags.EphemeralKeySet` so private keys are not persisted to disk.
- Default classification rules and certificate passwords are kept on the Mythic host (`folder_triage_rules.json`) rather than compiled into the plugin assembly; on the first `folder-triage` task for a callback, Mythic registers a `delete_after_fetch` file and the agent pulls it in memory via chunked transfer and caches it for subsequent runs.
