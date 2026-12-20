from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class InteractiveShellArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="shell",
                cli_name="shell",
                display_name="Shell",
                type=ParameterType.String,
                description="Path to an executable to run.",
            ),
        ]

    async def parse_arguments(self):
        if len(self.command_line.strip()) == 0:
            raise Exception("interactive-shell requires a path to an executable to run.\n\tUsage: {}".format(InteractiveShellCommand.help_cmd))
        if self.command_line[0] == "{":
            self.load_args_from_json_string(self.command_line)
        else:
            self.add_arg("shell", self.command_line)
        pass


class InteractiveShellCommand(CommandBase):
    cmd = "interactive-shell"
    needs_admin = False
    help_cmd = "interactive-shell [executable]"
    description = "Spawn an interactive session with an executable"
    version = 1
    supported_ui_features = ["task_response:interactive"]
    is_exit = False
    is_file_browse = False
    is_process_list = False
    is_download_file = False
    is_upload_file = False
    is_remove_file = False
    author = "@checkymander"
    argument_class = InteractiveShellArguments
    attackmapping = ["T1059", "T1059.004"]
    browser_script = BrowserScript(script_name="interactive-shell", author="@checkymander")
    attributes = CommandAttributes(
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