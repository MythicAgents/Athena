from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *
from .athena_utils.cli_parser import parse_cli_arguments


class JobKillArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="id",
                type=ParameterType.String,
                description="ID of the job to kill",
            )]

    def _validate_id(self):
        raw_id = self.get_arg("id")
        job_id = str(raw_id).strip() if raw_id is not None else ""
        if not job_id:
            raise ValueError(f"Job ID cannot be empty.\nUsage: {JobKillCommand.help_cmd}")
        self.add_arg("id", job_id)

    async def parse_arguments(self):
        parse_cli_arguments(self, ("id",), require_args=True, usage=JobKillCommand.help_cmd)
        self._validate_id()

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)
        self._validate_id()


class JobKillCommand(CommandBase):
    cmd = "job-kill"
    needs_admin = False
    help_cmd = "job-kill [taskid]"
    description = "Tasks Athena to exit a long running job."
    version = 1
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_upload_file = False
    is_remove_file = False
    author = "@checkymander"
    argument_class = JobKillArguments
    attackmapping = ["T1059"]
    browser_script = BrowserScript(script_name="job-kill", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response
    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
