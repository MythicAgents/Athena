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
        return {
            "table": [{
                "headers": [
                    {"plaintext": "domain", "type": "string"},
                    {"plaintext": "user", "type": "string"},
                    {"plaintext": "full_name", "type": "string", "fillWidth": true},
                ],
                "rows": [{
                    "domain": {"plaintext": data.domain || ""},
                    "user": {"plaintext": data.user || ""},
                    "full_name": {"plaintext": data.full_name || ""},
                }],
                "title": "Current User",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
