from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.mythicrpc_utilities import get_mythic_file, get_mythic_file_name, process_artifact_response
from .athena_utils.plugin_utilities import DirectSubcommandBase


class HttpServerHostArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="fileName",
                cli_name="filename",
                display_name="Hosted Path",
                type=ParameterType.String,
                description="Path name to serve the file at (e.g. payload.bin -> /payload.bin)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
            CommandParameter(
                name="file",
                cli_name="file",
                display_name="File",
                type=ParameterType.File,
                description="File to host in memory",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=True,
                        group_name="Default",
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=HttpServerHostCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class HttpServerHostCommand(DirectSubcommandBase):
    cmd = "http-server-host"
    parent_command = "http-server"
    needs_admin = False
    script_only = False
    help_cmd = "http-server-host -filename <hosted_name> -file <file_uuid>"
    description = "Host a file in memory on the running HTTP server"
    version = 1
    author = "@checkymander"
    argument_class = HttpServerHostArguments
    browser_script = BrowserScript(script_name="http-server", author="@checkymander")
    attackmapping = []
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        file_id = taskData.args.get_arg("file")
        file_name = (taskData.args.get_arg("fileName") or "").strip().lstrip("/")
        if not file_name:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="fileName is required.",
            )

        encoded_contents = await get_mythic_file(file_id)
        original_file_name = await get_mythic_file_name(file_id)

        return self.dispatch_to_parent(
            taskData,
            "host",
            params={
                "fileName": file_name,
                "fileContents": encoded_contents,
            },
            remove_args=("file",),
            display_params=f"host {original_file_name} at /{file_name}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
