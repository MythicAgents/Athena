from mythic_container.MythicCommandBase import *
from mythic_container.MythicRPC import *

class CaffeinateArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass


class CaffeinateCommand(CommandBase):
    cmd = "keep-awake"
    needs_admin = False
    help_cmd = "keep-awake"
    description = "Keep the computer awake, or let the computer sleep if keep-awake is already active"
    version = 1
    author = "@checkymander"
    argument_class = CaffeinateArguments
    attackmapping = ["T1005", "T1552.001"]
    browser_script = BrowserScript(script_name="keep-awake", author="@checkymander")
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        response = PTTaskCreateTaskingMessageResponse(
            TaskID=taskData.Task.ID,
            Success=True,
        )
        return response

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass