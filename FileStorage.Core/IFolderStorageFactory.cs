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
	public interface IFolderStorageFactory
	{
		/// <summary>
		/// Create new file storage if not exists
		/// </summary>
		/// <param name="name"></param>
		/// <returns></returns>
        IFolderStorage Create(string name);

		/// <summary>
		/// Return exists file storage
		/// </summary>
		/// <param name="name"></param>
		/// <returns></returns>
        IFolderStorage Get(string name);

		List<IFolderStorage> GetAll();

		List<string> GetNames();
	}

	/// <summary>
	/// <see cref="IFileStorageFactory{TValue}"/>
	/// </summary>
	public sealed class FolderStorageFactory : IFolderStorageFactory, IDisposable
	{
		internal IFileStorageSettings Settings { get; }
		private readonly NamedStorageCache<FolderStorage> _cache;

		public FolderStorageFactory(IFileStorageSettings fileStorageSettings, IFileStorageVirtual fileStorageVirtual, ILocalLogger localLogger)
		{
			Settings = fileStorageSettings;
			_cache = new NamedStorageCache<FolderStorage>(
				name => new FolderStorage(name, fileStorageSettings, fileStorageVirtual, localLogger),
				storage => storage.Log);
		}

		public IFolderStorage Create(string name) => _cache.Get(name);

		public IFolderStorage Get(string name) => _cache.Get(name);

		public List<IFolderStorage> GetAll() => GetNames().Select(Get).ToList();

		public List<string> GetNames() => _cache.Names();

		public void Dispose() => _cache.Dispose();
	}
}
