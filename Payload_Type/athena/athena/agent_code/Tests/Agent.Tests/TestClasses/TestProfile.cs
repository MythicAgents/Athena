using Agent.Interfaces;
using Agent.Models;

namespace Agent.Tests.TestInterfaces
{
    public sealed class TestProfile : IProfile
    {
        public event EventHandler<TaskingReceivedArgs>? SetTaskingReceived;

        public CheckinResponse? checkinResponse { get; set; }
        public GetTaskingResponse? getTaskingResponse { get; set; }
        public Func<Checkin, Task<CheckinResponse>>? CheckinHandler { get; set; }
        public List<Checkin> ReceivedCheckins { get; } = new();
        public int CheckinAttempts => ReceivedCheckins.Count;
        public bool StartBeaconCalled { get; private set; }
        public bool StopBeaconCalled { get; private set; }

        public TestProfile()
        {
        }

        public TestProfile(CheckinResponse? checkinResponse)
        {
            this.checkinResponse = checkinResponse;
        }

        public TestProfile(GetTaskingResponse? getTaskingResponse)
        {
            this.getTaskingResponse = getTaskingResponse;
        }

        public async Task<CheckinResponse> Checkin(Checkin checkin)
        {
            ReceivedCheckins.Add(checkin);

            if (CheckinHandler is not null)
            {
                return await CheckinHandler(checkin);
            }

            return checkinResponse ?? new CheckinResponse
            {
                status = "success",
                action = "checkin",
                id = Guid.NewGuid().ToString(),
                encryption_key = string.Empty,
                decryption_key = string.Empty,
                process_name = string.Empty,
            };
        }

        public Task StartBeacon()
        {
            StartBeaconCalled = true;
            GetTaskingResponse payload = getTaskingResponse ?? new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask>
                {
                    new ServerTask
                    {
                        id = Guid.NewGuid().ToString(),
                        command = "whoami",
                        parameters = string.Empty,
                    }
                },
                socks = new List<ServerDatagram>(),
                rpfwd = new List<ServerDatagram>(),
                delegates = new List<DelegateMessage>(),
            };

            SetTaskingReceived?.Invoke(this, new TaskingReceivedArgs(payload));
            return Task.CompletedTask;
        }

        public void RaiseTasking(TaskingReceivedArgs args)
        {
            SetTaskingReceived?.Invoke(this, args);
        }

        public bool StopBeacon()
        {
            StopBeaconCalled = true;
            return true;
        }
    }
}
