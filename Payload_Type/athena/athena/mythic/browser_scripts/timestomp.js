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
        let rows = [{
            "source": {"plaintext": data.source || ""},
            "destination": {"plaintext": data.destination || ""},
            "timestomped": {"plaintext": String(Boolean(data.timestomped))},
            "creation_time_utc": {"plaintext": data.creation_time_utc || ""},
            "last_write_time_utc": {"plaintext": data.last_write_time_utc || ""},
            "last_access_time_utc": {"plaintext": data.last_access_time_utc || ""},
        }];
        return {
            "table": [{
                "headers": [
                    {"plaintext": "source", "type": "string"},
                    {"plaintext": "destination", "type": "string", "fillWidth": true},
                    {"plaintext": "timestomped", "type": "string"},
                    {"plaintext": "creation_time_utc", "type": "string"},
                    {"plaintext": "last_write_time_utc", "type": "string"},
                    {"plaintext": "last_access_time_utc", "type": "string"},
                ],
                "rows": rows,
                "title": "Timestomp Result",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
