from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString

class DeleteMachineAccountArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="name",
                type=ParameterType.String,
                description="Machine account to delete",
                default_value="",
            )
        ]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
        else:
            raise ValueError("Missing arguments")
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)
    

class DeleteMachineAccountCommand(CoffCommandBase):
    cmd = "delete-machine-account"
    needs_admin = False
    help_cmd = """delete-machine-account [Computername]
    
Credit: The Outflank team for the original BOF - https://github.com/outflanknl/C2-Tool-Collection 
    """
    description = "Remove a computer account from the Active Directory domain."
    version = 1
    script_only = True
    supported_ui_features = ["T1136.002"]
    author = "Cornelis de Plaa (@Cn33liz)"
    argument_class = DeleteMachineAccountArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        return await self.dispatch_bof(
            taskData,
            "outflank_bofs/add_machine_account",
            "DelMachineAccount.o",
            encoded_args=[generateWString(taskData.args.get_arg("name"))],
            supported_archs=("x64",),
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass