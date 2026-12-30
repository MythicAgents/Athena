+++
title = "http-request"
chapter = false
weight = 10
hidden = false
+++


## Summary
Perform an HTTP or HTTPS request and return the status code and response body.

- Needs Admin: False  
- Version: 1  
- Author: @checkymander  

### Arguments

#### url

- Description: Target HTTP or HTTPS URL.  
- Required Value: True  
- Default Value: None  

#### method

- Description: HTTP request method (`GET`, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD`, `OPTIONS`).  
- Required Value: False  
- Default Value: GET  

#### headers

- Description: Optional JSON object of HTTP headers (e.g. `{"Authorization": "Bearer ..."}`).  
- Required Value: False  
- Default Value: None

#### cookies

- Description: Optional JSON object of cookies (e.g. `{"session": "abc123"}`).  
- Required Value: False  
- Default Value: None

#### body

- Description: Optional UTF-8 request body.
- Required Value: False
- Default Value: None

## Usage

```
http-request {"url": "https://example.com", "method": "GET", "headers": "{\"User-Agent\": \"Athena\"}", "cookies": "", "body": ""}
```

## MITRE ATT&CK Mapping

- T1071.001

## Detailed Summary

This command uses .NET `HttpClient` to execute a single HTTP/HTTPS request with automatic gzip/deflate decompression and `UseCookies = false` so explicit `cookies` and `headers` (including `Host` overrides and content headers) are sent verbatim. It supports `GET`, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD`, and `OPTIONS`, returning structured JSON containing `url`, `method`, `status_code`, and `body`.