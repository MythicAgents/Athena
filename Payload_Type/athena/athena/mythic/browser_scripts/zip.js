function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data)){
            if(data.error){
                return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
            }
            if(data.destination !== undefined){
                let fromSuffix = data.source ? ` from ${data.source}` : "";
                return {"plaintext": `Created zip archive ${data.destination}${fromSuffix}`};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
