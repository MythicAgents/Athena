function(task, responses){
    if(responses.length === 0){
        return {"plaintext": task.completed ? "Agent exited." : "Waiting for agent exit..."};
    }
    let combined = responses.join("").trim();
    try{
        let data = JSON.parse(combined);
        if(data && typeof data === "object" && !Array.isArray(data) && data.error){
            return {"plaintext": data.code ? `[${data.code}] ${data.error}` : data.error};
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
