from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString

class KListArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="purge",
                type=ParameterType.Boolean,
                description="Purge tickets",
                default_value=False,
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        )
                    ],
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



    

class KListCommand(CoffCommandBase):
    cmd = "klist"
    needs_admin = False
    help_cmd = "klist [-purge]"
    description = """Displays a list of currently cached Kerberos tickets, purges tickets if -purge is specified
    
    Credit: The Outflank team for the original BOF - https://github.com/outflanknl/C2-Tool-Collection"""
    version = 1
    script_only = True
    supported_ui_features = ["T1558.003"]
    author = "Cornelis de Plaa (@Cn33liz)"
    argument_class = KListArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )
    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        encoded_args = [generateWString("purge")] if taskData.args.get_arg("purge") else None

        return await self.dispatch_bof(
            taskData,
            "outflank_bofs/klist",
            "klist.{arch}.o",
            encoded_args=encoded_args,
            supported_archs=("x64",),
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
