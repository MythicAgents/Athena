from mythic_container.MythicCommandBase import *
from ..athena_utils.bof_utilities import CoffCommandBase, generateWString

class GetPasswordPolicyArguments(TaskArguments):
    def __init__(self, command_line, **kwargs):
        super().__init__(command_line, **kwargs)
        self.args = [
            CommandParameter(
                name="hostname",
                type=ParameterType.String,
                description="Hostname to enumerate the password policy of",
                parameter_group_info=[
                    ParameterGroupInfo(
                        required=False,
                        )
                    ],
            ),]

    async def parse_arguments(self):
        if len(self.command_line) > 0:
            if self.command_line[0] == "{":
                self.load_args_from_json_string(self.command_line)
        else:
            raise ValueError("Missing arguments")
    
    async def parse_dictionary(self, dictionary):
        self.load_args_from_dictionary(dictionary)


class GetPasswordPolicyCommand(CoffCommandBase):
    cmd = "get-password-policy"
    needs_admin = False
    help_cmd = "get-password-policy"
    description = """Get target server or domain's configured password policy and lockouts
    get-password-policy -hostname 127.0.0.1
    get-password-policy 127.0.0.1
    
    Credit: The TrustedSec team for the original BOF. - https://github.com/trustedsec/CS-Situational-Awareness-BOF/"""
    version = 1
    script_only = True
    supported_ui_features = ["T1087.002"]
    author = "@TrustedSec"
    argument_class = GetPasswordPolicyArguments
    attackmapping = []
    attributes = CommandAttributes(
        supported_os=[SupportedOS.Windows],
        builtin=False,
        load_only=True
    )

    async def create_go_tasking(self, taskData: PTTaskMessageAllData) -> PTTaskCreateTaskingMessageResponse:
        hostname = taskData.args.get_arg("hostname") or "localhost"
        return await self.dispatch_bof(
            taskData,
            "trusted_sec_bofs/get_password_policy",
            "get_password_policy.{arch}.o",
            encoded_args=[generateWString(hostname)],
        )


    async def process_response(self, task: PTTaskMessageAllData, response: any) -> PTTaskProcessResponseMessageResponse:
        pass
