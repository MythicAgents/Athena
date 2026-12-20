function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let parts = [];
    for(let i = 0; i < responses.length; i++){
        let raw = responses[i];
        if(!raw || !raw.trim()){
            continue;
        }
        let trimmed = raw.trim();
        try{
            let data = JSON.parse(trimmed);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    parts.push(data.code ? `[${data.code}] ${data.error}` : data.error);
                    continue;
                }
                if(data.module !== undefined && data.executed !== undefined){
                    let ep = data.entrypoint ? `.${data.entrypoint}` : "";
                    parts.push(data.executed
                        ? `Executed module ${data.module}${ep}.`
                        : `Failed to execute module ${data.module}${ep}.`);
                    continue;
                }
            }
        }catch(e){
            // Module output may be plaintext
        }
        parts.push(raw);
    }
    return {"plaintext": parts.length > 0 ? parts.join("\n") : responses.join("")};
}
