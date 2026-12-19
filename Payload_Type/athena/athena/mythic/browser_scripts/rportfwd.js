function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(Array.isArray(data)){
            if(data.length === 0){
                return {"plaintext": "No active reverse port forwards."};
            }
            let rows = [];
            for(let i = 0; i < data.length; i++){
                let listener = data[i];
                rows.push({
                    "lport": {"plaintext": listener.lport !== undefined && listener.lport !== null ? String(listener.lport) : ""},
                    "active": {"plaintext": listener.active !== undefined ? String(Boolean(listener.active)) : ""},
                });
            }
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "lport", "type": "number"},
                        {"plaintext": "active", "type": "string", "fillWidth": true},
                    ],
                    "rows": rows,
                    "title": "Active Reverse Port Forwards",
                }]
            };
        }
        if(data && typeof data === "object"){
            if(data.error && data.action === undefined){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            return {
                "table": [{
                    "headers": [
                        {"plaintext": "action", "type": "string"},
                        {"plaintext": "lport", "type": "number"},
                        {"plaintext": "rhost", "type": "string"},
                        {"plaintext": "rport", "type": "number"},
                        {"plaintext": "status", "type": "string", "fillWidth": true},
                    ],
                    "rows": [{
                        "action": {"plaintext": data.action || ""},
                        "lport": {"plaintext": data.lport !== undefined && data.lport !== null ? String(data.lport) : ""},
                        "rhost": {"plaintext": data.rhost || ""},
                        "rport": {"plaintext": data.rport !== undefined && data.rport !== null ? String(data.rport) : ""},
                        "status": {"plaintext": data.started ? "listening" : "stopped"},
                    }],
                    "title": "Reverse Port Forward",
                }]
            };
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
