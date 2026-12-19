function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "SOCKS5 proxy task completed." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": task.completed ? "SOCKS5 proxy task completed." : "Waiting for response..."};
    }
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.port !== undefined){
                return {
                    "table": [{
                        "headers": [
                            {"plaintext": "port", "type": "number"},
                            {"plaintext": "status", "type": "string", "fillWidth": true},
                        ],
                        "rows": [{
                            "port": {"plaintext": String(data.port)},
                            "status": {"plaintext": data.status || (data.started ? "started" : "stopped")},
                        }],
                        "title": "SOCKS5 Proxy",
                    }]
                };
            }
        }
    }catch(e){
        // Passthrough non-JSON output cleanly
    }
    return {"plaintext": combined};
}
