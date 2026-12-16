from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase

class DriverSigsArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

class DriverSigsCommand(CoffCommandBase):
    cmd = "driver-sigs"
    needs_admin = False
    help_cmd = "driver-sigs"
    description = """
Summary: checks drivers for known edr vendor names
Usage: driver-sigs

Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Situational-Awareness-BOF/
"""
    version = 1
    script_only = True
    supported_ui_features = []
    author = "@TrustedSec"
    argument_class = DriverSigsArguments
    attackmapping = ["T1652"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_bofs/driversigs",
            "driversigs.{arch}.o",
            timeout=30,
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass