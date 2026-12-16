from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase

class GetMachineAccountQuotaArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = []

    async def parse_arguments(self):
        pass

class GetMachineAccountQuotaCommand(CoffCommandBase):
    cmd = "get-machine-account-quota"
    needs_admin = False
    help_cmd = """
get-machine-account-quota
    
Credit: The Outflank team for the original BOF - https://github.com/outflanknl/C2-Tool-Collection
    """
    description = """Read the MachineAccountQuota value from the Active Directory domain."""
    version = 1
    script_only = True
    supported_ui_features = []
    author = "Cornelis de Plaa (@Cn33liz)"
    argument_class = GetMachineAccountQuotaArguments
    attackmapping = ["T1136.002"]
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "outflank_bofs/add_machine_account",
            "GetMachineAccountQuota.o",
            supported_archs=("x64",),
        )

    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
