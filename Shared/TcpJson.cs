using Newtonsoft.Json;
using System.Buffers;
using System.IO;

namespace FileStorage
{
    // JsonTextReader возвращает временный массив при Dispose, в том числе при ошибке.
    internal sealed class TcpJson : IArrayPool<char>
    {
        private static readonly TcpJson Pool = new();

        public char[] Rent(int minimumLength) => ArrayPool<char>.Shared.Rent(minimumLength);
        public void Return(char[] array)
        {
            if (array != null) ArrayPool<char>.Shared.Return(array);
        }

        internal static T Deserialize<T>(string text)
        {
            // Сохраняем пользовательские настройки и конвертеры Json.NET.
            if (JsonConvert.DefaultSettings != null)
                return JsonConvert.DeserializeObject<T>(text);

            using var input = new StringReader(text);
            using var reader = new JsonTextReader(input) { ArrayPool = Pool };
            var serializer = new JsonSerializer { CheckAdditionalContent = true };
            return serializer.Deserialize<T>(reader);
        }
    }
}
