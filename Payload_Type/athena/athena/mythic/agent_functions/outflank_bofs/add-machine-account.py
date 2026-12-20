from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString
from ..athena_utils.cli_parser import parse_cli_arguments

class AddMachineAccountArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="computername",
                type=ParameterType.String,
                description="Name of the machine account to add",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=0,
                        required=True,
                        )
                    ],
            ),
            CommandParameter(
                name="password",
                type=ParameterType.String,
                description="Password of the machine account to add",
                parameter_group_info=[
                    ParameterGroupInfo(
                        ui_position=1,
                        required=False,
                        )
                    ],
            )

        ]

    async def parse_arguments(self):
        parse_cli_arguments(
            self,
            ("computername", "password"),
            require_args=True,
            usage="add-machine-account -computername MyComputer [-password P@ssw0rd]",
        )
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)


    

class AddMachineAccountCommand(CoffCommandBase):
    cmd = "add-machine-account"
    needs_admin = False
    help_cmd = """add-machine-account -computername MyComputer [-password P@ssw0rd]
    
Credit: The Outflank team for the original BOF - https://github.com/outflanknl/C2-Tool-Collection
    """
    description = "Add a computer account to the Active Directory domain."
    version = 1
    script_only = True
    supported_ui_features = ["T1136.002"]
    author = "Cornelis de Plaa (@Cn33liz)"
    argument_class = AddMachineAccountArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        computername = taskData.args.get_arg("computername")
        password = taskData.args.get_arg("password") or ""
        encoded_args = [generateWString(computername)]
        if password:
            encoded_args.append(generateWString(password))

        return await self.dispatch_bof(
            taskData,
            "outflank_bofs/add_machine_account",
            "AddMachineAccount.o",
            encoded_args=encoded_args,
            supported_archs=("x64",),
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass

