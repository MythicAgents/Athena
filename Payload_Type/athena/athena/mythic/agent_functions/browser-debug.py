from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class BrowserDebugArguments(TaskArguments):

    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [            
            CommandParameter(
                name="debug_port",
                cli_name="debug_port",
                display_name="Debug Port",
                description="The port to use for browser debugging",
                type=ParameterType.Number,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        ui_position=0,
                        group_name="Default" # Many Args
                    ),
                ],
            ),
            CommandParameter(
                name="target",
                type=ParameterType.String,
                description="The target to set if using the default payload",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        name="Default",
                    ),
                ]
            ),
            CommandParameter(
                name="payload",
                type=ParameterType.File,
                description="Custom payloaed to use with CursedChrome",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=2,
                        required=False,
                        name="Default",
                    ),
                ]
            ),
            CommandParameter(
                name="cmdline",
                type=ParameterType.String,
                description="Spoofed cmdline to set when spawning browser",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=3,
                        required=False,
                        name="Default",
                    ),
                ]
            ),            
            CommandParameter(
                name="parent",
                type=ParameterType.Number,
                description="The parent process to spoof",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=4,
                        required=False,
                        name="Default",
                    ),
                ]
            ),            
            CommandParameter(
                name="path",
                type=ParameterType.String,
                description="Override the default paths for chrome.exe",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=5,
                        required=False,
                        name="Default",
                    ),
                ]
            ),]

    async def parse_arguments(self):
        pass


class BrowserDebugCommand(CommandBase):
    cmd = "browser-debug"
    needs_admin = False
    help_cmd = """
    browser-debug [-path C:\\Users\\checkymander\\chrome] [-parent 1234] [-cmdline "nothing to see here"] [-target ws://127.0.0.1:1234] [-debug_port 9222]"""
    description = "Interact with Chromium browsers via the remote debugging protocol."
    version = 1
    author = "@checkymander"
    supported_ui_features = ["task_response:interactive"]
    argument_class = BrowserDebugArguments
    attackmapping = ["T1185", "T1564.010", "T1539", "T1134.004"]
    browser_script = BrowserScript(script_name="browser-debug", author="@checkymander")
    attributes = CommandAttributes(
        load_only=False,
        builtin=False
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
            DisplayParams="",
        )
        return response
    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
