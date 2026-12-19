function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(!data || typeof data !== "object" || Array.isArray(data)){
            return {"plaintext": combined};
        }
        if(data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        let formatted = `${data.days || 0}d ${data.hours || 0}h ${data.minutes || 0}m ${data.seconds || 0}s`;
        return {
            "table": [{
                "headers": [
                    {"plaintext": "current_time_utc", "type": "string", "fillWidth": true},
                    {"plaintext": "uptime", "type": "string"},
                    {"plaintext": "uptime_ms", "type": "number"},
                ],
                "rows": [{
                    "current_time_utc": {"plaintext": data.current_time_utc || ""},
                    "uptime": {"plaintext": formatted},
                    "uptime_ms": {"plaintext": String(data.uptime_ms ?? 0)},
                }],
                "title": "Host Uptime",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
