from mythic_container.MythicRPC import *
from mythic_container.MythicCommandBase import *

class InteractiveEchoArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

class InteractiveEchoCommand(CommandBase):
    cmd = "interactive-echo"
    needs_admin = False
    help_cmd = "interactive-echo"
    description = "Starts an interactive echo session with the agent."
    version = 1
    author = "@checkymander"
    supported_ui_features = ["task_response:interactive"]
    argument_class = InteractiveEchoArguments
    attackmapping = ["T1005", "T1552.001"]
    browser_script = BrowserScript(script_name="interactive-echo", author="@checkymander")
    attributes = CommandAttributes(
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass