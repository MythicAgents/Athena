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
        if(task.status && task.status.includes("error") && typeof data.error === "string"){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        let rows = [];
        let keys = Object.keys(data);
        for(let i = 0; i < keys.length; i++){
            let key = keys[i];
            rows.push({
                "name": {"plaintext": key},
                "value": {"plaintext": data[key] !== null && data[key] !== undefined ? String(data[key]) : ""},
            });
        }
        return {
            "table": [{
                "headers": [
                    {"plaintext": "name", "type": "string", "width": 300},
                    {"plaintext": "value", "type": "string", "fillWidth": true},
                ],
                "rows": rows,
                "title": "Environment Variables",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
