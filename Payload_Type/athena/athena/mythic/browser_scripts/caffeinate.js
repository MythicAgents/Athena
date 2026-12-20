function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "No output from command." : "Waiting for response..."};
    }
    let combined = responses.join("\n");
    let lines = combined.split(/\r?\n/);
    let messages = [];
    for(let i = 0; i < lines.length; i++){
        let line = lines[i].trim();
        if(!line){
            continue;
        }
        try{
            let data = JSON.parse(line);
            if(data && typeof data === "object" && !Array.isArray(data)){
                if(data.error){
                    messages.push(data.code ? `[${data.code}] ${data.error}` : data.error);
                    continue;
                }
                if(data.active !== undefined){
                    messages.push(data.active ? "Caffeinate active: keeping system awake." : "Caffeinate stopped: system may sleep.");
                    continue;
                }
            }
            messages.push(line);
        }catch(e){
            messages.push(line);
        }
    }
    return {"plaintext": messages.length > 0 ? messages.join("\n") : combined};
}
