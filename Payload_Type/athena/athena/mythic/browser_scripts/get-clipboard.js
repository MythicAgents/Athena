function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    if(!combined){
        return {"plaintext": "Clipboard is empty."};
    }
    try{
        let data = JSON.parse(combined);
        if(!data || typeof data !== "object" || Array.isArray(data)){
            return {"plaintext": combined};
        }
        if(data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        if(!data.has_content){
            return {"plaintext": "Clipboard is empty."};
        }
        return {"plaintext": data.text || ""};
    }catch(e){
        return {"plaintext": combined};
    }
}
