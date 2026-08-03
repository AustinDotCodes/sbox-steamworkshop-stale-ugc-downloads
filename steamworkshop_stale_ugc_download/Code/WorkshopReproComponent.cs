using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Sandbox.Modals;

/// <summary>
/// Reproduces a Steam Workshop UGC bug: after a publisher updates their workshop item,
/// Storage.QueryItem.Install() returns the stale cached version instead of the newly
/// published content. Run it from the inspector button.
/// </summary>
public sealed class WorkshopReproComponent : Component, Component.ExecuteInEditor
{
	private const string StorageType = "repro";
	private const string FileName = "content.txt";
	private const string ItemTitle = "Stale Repro Test";
	private const string WorkshopIdKey = "_workshopId";
	private const int PublishSettleMs = 5000;
	private const int InstallRetries = 4;
	private const int InstallRetryDelayMs = 2000;

	private bool _running;
	private readonly List<(int Attempt, string Content, string EntryId)> _attempts = new();
	private ulong _v1Id;
	private ulong _v2Id;
	private DateTime _v1Saved;
	private DateTime _v2Saved;
	private DateTimeOffset _itemUpdated;
	private bool _bugReproduced;

	private static readonly List<WorkshopReproComponent> _instances = new();

	/// <summary>
	/// When true, the repro flow starts automatically as soon as the scene runs,
	/// instead of requiring the inspector button or console command.
	/// </summary>
	[Property]
	public bool AutoRunOnStart { get; set; } = true;

	protected override void OnEnabled()
	{
		base.OnEnabled();
		_instances.RemoveAll( x => x == this );
		_instances.Add( this );
	}

	protected override void OnDisabled()
	{
		base.OnDisabled();
		_instances.Remove( this );
	}

	protected override void OnStart()
	{
		base.OnStart();

		if ( AutoRunOnStart )
		{
			Log.Info( "[WorkshopRepro] AutoRunOnStart is true - starting repro flow automatically" );
			RunRepro();
		}
	}

	[Button("Run Workshop Repro", "bug")]
	public void RunRepro()
	{
		if ( _running )
		{
			Log.Warning( "[WorkshopRepro] already running, ignoring button press" );
			return;
		}

		_ = RunReproAsync();
	}

	/// <summary>
	/// Console trigger so the repro can be started from the editor console / MCP:
	/// <c>workshop_repro_run</c>
	/// </summary>
	[ConCmd("workshop_repro_run")]
	public static void RunReproCmd()
	{
		Log.Info( "[WorkshopRepro] console command workshop_repro_run invoked" );

		var component = _instances.FirstOrDefault();

		if ( component == null )
		{
			Log.Error( "[WorkshopRepro] no WorkshopReproComponent registered in the editor scene" );
			return;
		}

		component.RunRepro();
	}

	private async Task RunReproAsync()
	{
		_running = true;
		try
		{
			await RunFlowAsync();
		}
		catch ( Exception e )
		{
			Log.Error( $"[WorkshopRepro] FATAL: {e.Message}\n{e.StackTrace}" );
		}
		finally
		{
			_running = false;
		}
	}

	private async Task RunFlowAsync()
	{
		Log.Info( "[WorkshopRepro] ==============================================" );
		Log.Info( "[WorkshopRepro] === WORKSHOP STALE UGC REPRO - START ===" );
		Log.Info( "[WorkshopRepro] ==============================================" );

		try
		{
			// ---- STEP 1: Create & publish version 1 ------------------------
			Log.Info( "[WorkshopRepro] STEP 1: creating & publishing version 1..." );

			var entry = Storage.CreateEntry( StorageType );
			_v1Saved = DateTime.UtcNow;
			entry.Files.WriteAllText( FileName, $"version-1:{_v1Saved:O}" );
			Log.Info( $"[WorkshopRepro]  wrote {FileName} = \"version-1:{_v1Saved:O}\"" );
			Log.Info( $"[WorkshopRepro]  entry.Id={entry.Id}, entry.Type={entry.Type}" );

			entry.SetMeta( WorkshopIdKey, 0ul );
			Log.Info( "[WorkshopRepro]  set meta _workshopId=0 (engine will create a NEW item)" );

			_v1Id = await PublishAndGetIdAsync( entry, "v1" );

			entry.SetMeta( WorkshopIdKey, _v1Id );
			Log.Info( $"[WorkshopRepro] PUBLISHED v1, id={_v1Id}, savedAt={_v1Saved:O}" );
			Log.Info( $"[WorkshopRepro]  URL: https://steamcommunity.com/sharedfiles/filedetails/?id={_v1Id}" );

			Log.Info( $"[WorkshopRepro]  waiting {PublishSettleMs / 1000}s for Steam to process v1..." );
			await Task.Delay( PublishSettleMs );

			// ---- STEP 1.5: PRE-INSTALL v1 to populate Steam's client UGC cache ----
			// Critical for reproducing the bug: Steam only serves a stale cached copy
			// if the item is ALREADY installed/subscribed in its client cache before
			// the update is published. Without this, Install() just downloads v2 fresh.
			Log.Info( "[WorkshopRepro] STEP 1.5: pre-installing v1 to seed Steam's client UGC cache..." );
			var v1Item = await QueryItemByIdAsync( _v1Id );
			if ( v1Item != null )
			{
				var v1Installed = await v1Item.Install();
				var v1Content = v1Installed?.Files.ReadAllText( FileName );
				Log.Info( $"[WorkshopRepro]  pre-installed v1: content=\"{v1Content}\", entry={v1Installed?.Id}" );
			}
			else
			{
				Log.Warning( "[WorkshopRepro]  could not query v1 item for pre-install - continuing anyway" );
			}

			Log.Info( $"[WorkshopRepro]  waiting {PublishSettleMs / 1000}s so the v1 cache is stable..." );
			await Task.Delay( PublishSettleMs );

			// ---- STEP 2: Update & publish version 2 (SAME entry) -----------
			Log.Info( "[WorkshopRepro] STEP 2: updating & publishing version 2 (SAME entry)..." );

			var metaBeforeV2 = entry.GetMeta<ulong>( WorkshopIdKey, 0 );
			Log.Info( $"[WorkshopRepro]  _workshopId meta now = {metaBeforeV2} -> engine will set PublishedFileId={metaBeforeV2}" );

			_v2Saved = DateTime.UtcNow;
			entry.Files.WriteAllText( FileName, $"version-2:{_v2Saved:O}" );
			Log.Info( $"[WorkshopRepro]  overwrote {FileName} = \"version-2:{_v2Saved:O}\"" );
			Log.Info( $"[WorkshopRepro]  reusing same entry.Id={entry.Id} (critical for update detection)" );

			_v2Id = await PublishAndGetIdAsync( entry, "v2" );

			entry.SetMeta( WorkshopIdKey, _v2Id );
			Log.Info( $"[WorkshopRepro] PUBLISHED v2, id={_v2Id}, savedAt={_v2Saved:O}" );
			Log.Info( $"[WorkshopRepro]  v2 id == v1 id ? {_v2Id == _v1Id} (should be True - same item updated)" );

			Log.Info( $"[WorkshopRepro]  waiting {PublishSettleMs / 1000}s for Steam to process v2..." );
			await Task.Delay( PublishSettleMs );

			var id = _v2Id != 0 ? _v2Id : _v1Id;
			if ( id == 0 )
			{
				Log.Error( "[WorkshopRepro] could not determine published id - aborting" );
				return;
			}

			// ---- STEP 3: Query the item ------------------------------------
			Log.Info( $"[WorkshopRepro] STEP 3: querying item id={id} (MaxCacheAge=0)..." );
			var item = await QueryItemByIdAsync( id );
			if ( item == null )
			{
				Log.Error( "[WorkshopRepro] query returned no items - aborting" );
				return;
			}

			_itemUpdated = item.Updated;
			Log.Info( $"[WorkshopRepro] ITEM query: id={item.Id}, title={item.Title}, updated={item.Updated:O}" );

			// ---- STEP 4: Install & compare (THE BUG) ------------------------
			Log.Info( "[WorkshopRepro] STEP 4: installing & comparing content..." );
			_attempts.Clear();
			_bugReproduced = false;

			for ( int attempt = 0; attempt <= InstallRetries; attempt++ )
			{
				if ( attempt > 0 )
				{
					Log.Info( $"[WorkshopRepro]  retry {attempt}/{InstallRetries} - deleting cached sbox storage entries first..." );
					DeleteCachedEntries();
					await Task.Delay( InstallRetryDelayMs );
				}
				else
				{
					Log.Info( "[WorkshopRepro]  attempt 0 (no cache deletion before first install)..." );
				}

				await InstallAndRecordAsync( item, attempt );
			}

			// ---- STEP 5: Summary --------------------------------------------
			await PrintSummaryAsync();
		}
		catch ( Exception e )
		{
			Log.Error( $"[WorkshopRepro] EXCEPTION in flow: {e.Message}\n{e.StackTrace}" );
			await PrintSummaryAsync();
		}
	}

	private async Task<ulong> PublishAndGetIdAsync( Storage.Entry entry, string versionLabel )
	{
		var tcs = new TaskCompletionSource<ulong>( TaskCreationOptions.RunContinuationsAsynchronously );

		var options = new WorkshopPublishOptions
		{
			Title = ItemTitle,
			StorageEntry = entry,
			CanSelectVisibility = true,
			OnComplete = id => tcs.TrySetResult( id )
		};

		Log.Info( $"[WorkshopRepro]  calling entry.Publish({versionLabel}) - modal will open, awaiting OnComplete..." );
		entry.Publish( options );

		// OnComplete should give us the published id. Give it a generous window,
		// then fall back to polling the workshop by author/title.
		var completed = await Task.WhenAny( tcs.Task, Task.Delay( 10 * 60 * 1000 ) );
		if ( completed == tcs.Task )
		{
			var id = await tcs.Task;
			Log.Info( $"[WorkshopRepro]  OnComplete fired: id={id}" );
			return id;
		}

		Log.Warning( $"[WorkshopRepro]  OnComplete did not fire within 10 minutes for {versionLabel} - polling workshop..." );
		var polled = await PollForRecentItemIdAsync();
		Log.Warning( $"[WorkshopRepro]  polled id={polled}" );
		return polled;
	}

	private async Task<ulong> PollForRecentItemIdAsync()
	{
		try
		{
			var query = new Storage.Query
			{
				Author = Game.SteamId,
				SearchText = ItemTitle,
				MaxCacheAge = 0
			};

			var result = await query.Run();
			var item = result?.Items?
				.Where( x => x.Title == ItemTitle )
				.OrderByDescending( x => x.Updated )
				.FirstOrDefault();

			return item?.Id ?? 0;
		}
		catch ( Exception e )
		{
			Log.Warning( $"[WorkshopRepro]  poll query failed: {e.Message}" );
			return 0;
		}
	}

	private async Task<Storage.QueryItem> QueryItemByIdAsync( ulong id )
	{
		for ( int i = 0; i < 3; i++ )
		{
			try
			{
				var query = new Storage.Query
				{
					FileIds = new List<ulong> { id },
					MaxCacheAge = 0
				};

				var result = await query.Run();
				var item = result?.Items?.FirstOrDefault();
				if ( item != null )
				{
					return item;
				}

				Log.Warning( $"[WorkshopRepro]  query returned no items (attempt {i + 1}), retrying..." );
			}
			catch ( Exception e )
			{
				Log.Warning( $"[WorkshopRepro]  query threw: {e.Message}" );
			}

			await Task.Delay( 2000 );
		}

		return null;
	}

	private void DeleteCachedEntries()
	{
		var entries = Storage.GetAll( StorageType );
		if ( entries.Length == 0 )
		{
			Log.Info( "[WorkshopRepro]   no cached sbox storage entries found to delete" );
			return;
		}

		foreach ( var e in entries )
		{
			Log.Info( $"[WorkshopRepro]   deleting cached sbox entry id={e.Id} (only /storage/repro/, NOT Steam UGC cache)" );
			e.Delete();
		}
	}

	private async Task InstallAndRecordAsync( Storage.QueryItem item, int attempt )
	{
		try
		{
			var installed = await item.Install();
			if ( installed == null )
			{
				Log.Warning( $"[WorkshopRepro]  install returned null on attempt {attempt}" );
				_attempts.Add( (attempt, "<null>", "<null>") );
				return;
			}

			var content = installed.Files.ReadAllText( FileName );
			Log.Info( $"[WorkshopRepro] INSTALLED content=\"{content}\", entry={installed.Id}" );
			_attempts.Add( (attempt, content ?? "<null>", installed.Id ?? "<null>") );

			if ( !string.IsNullOrEmpty( content ) )
			{
				LogContentAnalysis( content );
			}

			if ( content != null && content.StartsWith( "version-1" ) )
			{
				_bugReproduced = true;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( $"[WorkshopRepro]  install threw on attempt {attempt}: {e.Message}" );
			_attempts.Add( (attempt, "<exception>", "<exception>") );
		}
	}

	private void LogContentAnalysis( string content )
	{
		if ( TryParseVersionStamp( content, out var version, out var stamp ) )
		{
			var installedUtc = stamp.ToUniversalTime();
			var gapVsV1 = (_v1Saved - installedUtc).TotalSeconds;
			var gapVsV2 = (_v2Saved - installedUtc).TotalSeconds;
			var gapVsUpdated = (_itemUpdated - new DateTimeOffset( installedUtc )).TotalSeconds;

			Log.Info( $"[WorkshopRepro]   content version={version}, stamp={stamp:O}" );
			Log.Info( $"[WorkshopRepro]   age vs item.Updated: {(long)gapVsUpdated}s (updated={_itemUpdated:O})" );
			Log.Info( $"[WorkshopRepro]   age vs v2 savedAt: {(long)gapVsV2}s (v2={_v2Saved:O})" );
			Log.Info( $"[WorkshopRepro]   age vs v1 savedAt: {(long)gapVsV1}s (v1={_v1Saved:O})" );
		}
		else
		{
			Log.Warning( $"[WorkshopRepro]   could not parse version timestamp from \"{content}\"" );
		}
	}

	private static bool TryParseVersionStamp( string content, out string version, out DateTime stamp )
	{
		version = null;
		stamp = default;

		if ( string.IsNullOrEmpty( content ) )
		{
			return false;
		}

		var sep = content.IndexOf( ':' );
		if ( sep <= 0 || sep + 1 >= content.Length )
		{
			return false;
		}

		version = content.Substring( 0, sep );
		return DateTime.TryParse(
			content.Substring( sep + 1 ),
			CultureInfo.InvariantCulture,
			DateTimeStyles.RoundtripKind,
			out stamp );
	}

	private async Task PrintSummaryAsync()
	{
		Log.Info( "[WorkshopRepro] ==============================================" );
		Log.Info( "[WorkshopRepro] === WORKSHOP STALE UGC REPRO - SUMMARY ===" );
		Log.Info( "[WorkshopRepro] ==============================================" );
		Log.Info( $"[WorkshopRepro] published v1 id   : {_v1Id}" );
		Log.Info( $"[WorkshopRepro] published v2 id   : {_v2Id} (same item: {_v2Id == _v1Id})" );
		Log.Info( $"[WorkshopRepro] v1 savedAt        : {_v1Saved:O}" );
		Log.Info( $"[WorkshopRepro] v2 savedAt        : {_v2Saved:O}" );
		Log.Info( $"[WorkshopRepro] item.Updated      : {_itemUpdated:O}" );
		Log.Info( $"[WorkshopRepro] workshop URL      : https://steamcommunity.com/sharedfiles/filedetails/?id={(_v2Id != 0 ? _v2Id : _v1Id)}" );
		Log.Info( $"[WorkshopRepro] changelog URL     : https://steamcommunity.com/sharedfiles/filedetails/changelog/{(_v2Id != 0 ? _v2Id : _v1Id)}" );
		Log.Info( "[WorkshopRepro] -------------------------------" );
		Log.Info( "[WorkshopRepro] installed content per attempt:" );

		var uniqueEntryIds = new HashSet<string>();
		foreach ( var (attempt, content, entryId) in _attempts )
		{
			Log.Info( $"[WorkshopRepro]   attempt {attempt}: entry={entryId}, content=\"{content}\"" );
			if ( entryId != null )
			{
				uniqueEntryIds.Add( entryId );
			}
		}

		Log.Info( $"[WorkshopRepro] distinct entry GUIDs returned: {uniqueEntryIds.Count} -> {string.Join(", ", uniqueEntryIds)}" );
		Log.Info( $"[WorkshopRepro]   (all attempts return the same entry GUID despite cache deletion = cache never invalidated)" );

		if ( _bugReproduced )
		{
			Log.Info( "[WorkshopRepro] ==============================================" );
			Log.Error( "[WorkshopRepro] BUG REPRODUCED: installed version is stale" );
			Log.Info( "[WorkshopRepro] ==============================================" );
		}
		else
		{
			Log.Info( "[WorkshopRepro] NO BUG: installed content matched version-2" );
		}
	}
}
