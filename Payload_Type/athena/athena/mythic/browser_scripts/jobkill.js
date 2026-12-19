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
            if(data.job_id !== undefined){
                return {"plaintext": `Cancellation requested for job ${data.job_id}`};
            }
        }
        return {"plaintext": combined};
    }catch(e){
        return {"plaintext": combined};
    }
}
