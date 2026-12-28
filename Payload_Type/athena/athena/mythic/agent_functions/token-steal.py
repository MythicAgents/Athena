from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments
from .athena_utils.plugin_utilities import DirectSubcommandBase


class TokenStealArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="pid",
                cli_name="pid",
                display_name="PID",
                description="Process ID to duplicate the access token from",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        group_name="Default",
                        ui_position=0,
                    )
                ],
            ),
        ]

    async def parse_arguments(self):
        load_json_arguments(self, require_args=True, usage=TokenStealCommand.help_cmd)

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class TokenStealCommand(DirectSubcommandBase):
    cmd = "token-steal"
    parent_command = "token"
    needs_admin = False
    script_only = False
    help_cmd = "token-steal <pid>"
    description = "Duplicate an access token from an existing process"
    version = 1
    author = "@checkymander"
    argument_class = TokenStealArguments
    browser_script = BrowserScript(script_name="token", author="@checkymander")
    attackmapping = ["T1134.001"]
    attributes = CommandAttributes(
        load_only=True,
        builtin=False,
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        pid = taskData.args.get_arg("pid")
        if pid is None or isinstance(pid, bool) or not isinstance(pid, int) or pid <= 0:
            return PTTaskCreateTaskingMessageResponse(
                TaskID=taskData.Task.ID,
                Success=False,
                Error="A positive integer process ID (pid) is required.",
            )

        return self.dispatch_to_parent(
            taskData,
            "steal",
            display_params=f"steal token from PID {pid}",
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
