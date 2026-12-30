+++
title = "coff"
chapter = false
weight = 10
hidden = false
+++

## Summary
Athena implementation of the [RunOF Project](https://github.com/nettitude/RunOF) used to execute COFF/BOF files in the agent process. Supports both synchronous execution and asynchronous background BOFs.

- Needs Admin: False  
- Version: 1  
- Author: @checkymander  

### Arguments

#### coffFile

- Description: The COFF file to execute in the agent process 
- Required Value: True  
- Default Value: None  

#### functionName

- Description: The function name in the BOF to execute
- Required Value: False  
- Default Value: go  

#### arguments

- Description: The generated arguments that are to be provided to the BOF
- Required Value: False  
- Default Value: n/a

#### timeout

- Description: The timeout to wait for a synchronous BOF to finish executing (in seconds). Ignored for async BOFs; async mode allows `0`.
- Required Value: False  
- Default Value: 30  

#### async

- Description: Run the COFF asynchronously in the background and stream NDJSON events (`started`, `output`, `completed`) until exit or `job-kill`. Automatically enabled if the COFF imports `BeaconWakeup` or `BeaconGetStopJobEvent`.
- Required Value: False  
- Default Value: false  

## Async BOF APIs
When a COFF imports either of the following APIs (or `async` is set to `true`), Athena runs it in asynchronous mode with thread-safe managed `BeaconOutput` and `BeaconPrintf` handlers:

```c
DECLSPEC_IMPORT void   BeaconWakeup(void);
DECLSPEC_IMPORT HANDLE BeaconGetStopJobEvent(void);
```

- `BeaconWakeup()`: Immediately flushes buffered async output and signals sleeping C2 profiles to check in without enabling proxy burst polling.
- `BeaconGetStopJobEvent()`: Returns a manual-reset event handle that is signaled when the job is cancelled via `job-kill`.

Running async COFF jobs appear in `jobs` and can be stopped cooperatively with `job-kill <task-id>`. If the BOF does not exit within the stop grace period (5 seconds), its thread is terminated before COFF memory is cleared and freed.

## Usage
The coff command is recommended to be configured via the modal which can be accessed by typing the following and pressing enter

```
coff
```

## MITRE ATT&CK Mapping
- T1620 (Reflective Code Loading)

## Detailed Summary
