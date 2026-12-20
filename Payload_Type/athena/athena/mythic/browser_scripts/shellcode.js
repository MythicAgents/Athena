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
            if(data.executed !== undefined){
                let sizeStr = data.size !== undefined ? ` (${data.size} bytes)` : "";
                return {"plaintext": data.executed ? `Shellcode executed${sizeStr}.` : `Shellcode execution failed${sizeStr}.`};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
