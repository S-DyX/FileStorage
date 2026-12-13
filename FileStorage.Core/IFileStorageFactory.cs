using System;
using System.Collections.Generic;
using System.Linq;
using FileStorage.Core.Interfaces;
using FileStorage.Core.Interfaces.Settings;

namespace FileStorage.Core
{
	/// <summary>
	/// File storage factory
	/// </summary>
	/// <typeparam name="TValue"></typeparam>
	public interface IFileStorageFactory<TValue>
	{
		/// <summary>
		/// Create new file storage if not exists
		/// </summary>
		/// <param name="name"></param>
		/// <returns></returns>
		IFileStorage<TValue> Create(string name);

		/// <summary>
		/// Return exists file storage
		/// </summary>
		/// <param name="name"></param>
		/// <returns></returns>
		IFileStorage<TValue> Get(string name);

		List<IFileStorage<TValue>> GetAll();

		List<TValue> GetNames();
	}

	/// <summary>
	/// <see cref="IFileStorageFactory{TValue}"/>
	/// </summary>
	public sealed class FileStorageFactory : IFileStorageFactory<string>, IDisposable
	{
		internal IFileStorageSettings Settings { get; }
		private readonly NamedStorageCache<FileStorage> _cache;

		public FileStorageFactory(IFileStorageSettings fileStorageSettings, IFileStorageVirtual fileStorageVirtual, ILocalLogger localLogger)
		{
			Settings = fileStorageSettings;
			_cache = new NamedStorageCache<FileStorage>(
				name => new FileStorage(name, fileStorageSettings, fileStorageVirtual, localLogger),
				storage => storage.Log);
		}

		public IFileStorage<string> Create(string name) => _cache.Get(name);

		public IFileStorage<string> Get(string name) => _cache.Get(name);

		public List<IFileStorage<string>> GetAll() => GetNames().Select(Get).ToList();

		public List<string> GetNames() => _cache.Names();

		public void Dispose() => _cache.Dispose();
	}
}
