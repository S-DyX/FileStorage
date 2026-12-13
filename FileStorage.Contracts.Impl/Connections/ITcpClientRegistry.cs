using FileStorage.Core.Interfaces;
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Linq;
using System.Threading.Tasks;

namespace FileStorage.Contracts.Impl.Connections
{
    public interface ITcpClientRegistry : IDisposable
    {
        TcpClientContainer AddCommand(TcpClient client, NetworkStream stream, string token, IMessageProcessingService messageProcessingService);
        void Start();
        void Stop();

    }
    public sealed class TcpClientRegistry : ITcpClientRegistry
    {
        private readonly ILocalLogger _localLogger;

        private readonly HashSet<TcpClientContainer> _commands = new HashSet<TcpClientContainer>();


        public TcpClientRegistry(ILocalLogger localLogger)
        {
            _localLogger = localLogger;
        }

        public TcpClientContainer AddCommand(TcpClient client,
            NetworkStream stream,
            string robot,
            IMessageProcessingService messageProcessingService)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            if (robot == null)
            {
                return null;
            }

            var tcpChatClient = new TcpClientContainer(client, null, stream, messageProcessingService, _localLogger, TcpClientTypes.ReadFile);
            lock (_commands)
            {
                _commands.Add(tcpChatClient);
                tcpChatClient.StopEvent += Remove;
                try
                {
                    tcpChatClient.Start();
                }
                catch
                {
                    Remove(tcpChatClient);
                    throw;
                }
            }
            return tcpChatClient;
        }

        private void Remove(TcpClientContainerBase client)
        {
            lock (_commands)
            {
                client.StopEvent -= Remove;
                _commands.Remove((TcpClientContainer)client);
            }
        }

        public void Start()
        {
            lock (_commands)
            {
                foreach (var client in _commands)
                    client.Start();
            }
        }

        internal Task Completion { get; private set; } = Task.CompletedTask;

        public void Stop()
        {
            TcpClientContainer[] clients;
            lock (_commands)
            {
                clients = _commands.ToArray();
                if (clients.Length == 0)
                    return;
                _commands.Clear();
                Completion = Task.WhenAll(clients.Select(client => client.Completion).Append(Completion));
                foreach (var client in clients)
                    client.StopEvent -= Remove;
            }
            foreach (var client in clients)
                client.Stop();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
