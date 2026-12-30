using Agent.Interfaces;
using Agent.Models;

namespace Agent.Tests.TestInterfaces
{
    public sealed class TestProfile : IProfile
    {
        public string Name { get; set; } = "test";
        public event EventHandler<TaskingReceivedArgs>? SetTaskingReceived;

        public CheckinResponse? checkinResponse { get; set; }
        public GetTaskingResponse? getTaskingResponse { get; set; }
        public Func<Checkin, Task<CheckinResponse>>? CheckinHandler { get; set; }
        public Func<Task>? StartBeaconHandler { get; set; }
        public List<Checkin> ReceivedCheckins { get; } = new();
        public int CheckinAttempts => ReceivedCheckins.Count;
        public int StartBeaconAttempts { get; private set; }
        public bool StartBeaconCalled { get; private set; }
        public bool StopBeaconCalled { get; private set; }
        public bool HasBeaconFailed { get; set; }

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

        public async Task StartBeacon()
        {
            StartBeaconAttempts++;
            StartBeaconCalled = true;
            if (StartBeaconHandler is not null)
            {
                await StartBeaconHandler();
                return;
            }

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
