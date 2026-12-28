from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

from .athena_utils.mythicrpc_utilities import process_artifact_response
from .athena_utils.param_utilities import load_json_arguments


class KeyloggerArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="action",
                cli_name="action",
                display_name="Action",
                type=ParameterType.ChooseOne,
                choices=["start", "stop"],
                default_value="start",
                description="Start or stop (prefer keylogger-start and keylogger-stop)",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=True,
                        ui_position=0,
                        group_name="Default",
                    )
                ],
            )
        ]

    async def parse_arguments(self):
        if not load_json_arguments(self):
            self.add_arg("action", "start")

    async def parse_dictionary(self, dictionary_arguments):
        self.load_args_from_dictionary(dictionary_arguments)


class KeyloggerCommand(CommandBase):
    cmd = "keylogger"
    needs_admin = False
    help_cmd = """Prefer the dedicated commands: keylogger-start, keylogger-stop

keylogger start
keylogger stop"""
    description = "Start or stop the keylogger plugin"
    version = 1
    author = "@checkymander"
    attackmapping = ["T1056.001"]
    argument_class = KeyloggerArguments
    browser_script = BrowserScript(script_name="keylogger", author="@checkymander")
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        action = (taskData.args.get_arg("action") or "start").strip().lower()
        taskData.args.add_arg("action", action)
        return PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams=action,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        return await process_artifact_response(task, response)
