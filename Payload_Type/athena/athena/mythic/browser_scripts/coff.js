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
            if(data.output !== undefined){
                let text = String(data.output);
                if(data.exit_code !== undefined){
                    text = text.length > 0
                        ? `${text.replace(/\r?\n$/, "")}\nExit Code: ${data.exit_code}`
                        : `Exit Code: ${data.exit_code}`;
                }
                return {"plaintext": text};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
