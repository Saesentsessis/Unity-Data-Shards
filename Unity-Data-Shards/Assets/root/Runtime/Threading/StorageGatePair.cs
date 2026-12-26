namespace Saesentsessis.Persistence.Threading
{
	/// <summary>
	/// The gates <see cref="StorageGate.EnterPair"/> entered for two resources: two, or one when both
	/// resources share a stripe. <see cref="Exit"/> releases what was entered, in reverse order.
	/// </summary>
	internal readonly struct StorageGatePair
	{
		private readonly StorageGateHold _first;
		private readonly StorageGateHold _second;

		internal StorageGatePair(StorageGateHold first, StorageGateHold second)
		{
			_first = first;
			_second = second;
		}

		public void Exit()
		{
			_second.Exit();
			_first.Exit();
		}
	}
}
