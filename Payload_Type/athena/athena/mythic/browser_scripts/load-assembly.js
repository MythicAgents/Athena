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
                    {"plaintext": "loaded", "type": "string"},
                ],
                "rows": [{
                    "loaded": {"plaintext": String(Boolean(data.loaded))},
                }],
                "title": "Assembly Load Result",
            }]
        };
    }catch(e){
        return {"plaintext": combined};
    }
}
