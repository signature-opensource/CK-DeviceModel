using CK.Core;
using Shouldly;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;
using CK.IO.DeviceModel;

namespace CK.DeviceModel.Tests;

[TestFixture]
public class ActiveDeviceTests
{
    class EventCollector
    {
        public readonly List<object> Events = new List<object>();

        public EventCollector( IActiveDevice device, bool useAllEvent )
        {
            if( useAllEvent )
            {
                device.AllEvent.Sync += ( m, e ) => Events.Add( e );
            }
            else
            {
                device.LifetimeEvent.Sync += ( m, e ) => LockedAdd( e );
                if( device is IActiveDevice<ScaleEvent> scale )
                {
                    scale.DeviceEvent.Sync += ( m, e ) => LockedAdd( e );
                }
                else if( device is IActiveDevice<SimpleScaleEvent> simple )
                {
                    simple.DeviceEvent.Sync += ( m, e ) => LockedAdd( e );
                }
            }
        }

        void LockedAdd( object e )
        {
            lock( Events )
            {
                Events.Add( e );
            }
        }

        /// <summary>
        /// Replaces "SimpleScale" by "Scale" strings make <see cref="SimpleScaleEvent"/> look like <see cref="ScaleEvent"/>.
        /// </summary>
        /// <returns></returns>
        public IEnumerable<string> GetScaleEvents()
        {
            return Snapshot().Select( e => e.ToString()!.Replace( "SimpleScale", "Scale" ) );
        }

        /// <summary>
        /// Gets the events collected so far.
        /// </summary>
        /// <returns>The events.</returns>
        public object[] Snapshot()
        {
            lock( Events )
            {
                return Events.ToArray();
            }
        }

    }


    [TestCase( "SimpleScale", "RunningReset", "UseAllEvent" )]
    [TestCase( "SimpleScale", "RunningReset", "UseLifetimeAndDeviceEvent" )]
    [TestCase( "SimpleScale", "StoppedReset", "UseAllEvent" )]
    [TestCase( "SimpleScale", "StoppedReset", "UseLifetimeAndDeviceEvent" )]
    [CancelAfter( 10000 )]
    public async Task collecting_lifetime_reset_and_measure_events_Async( string type, string mode, string useAllEvent, CancellationToken cancellation )
    {
        IDeviceHost host = type == "SimpleScale"
                           ? new SimpleScaleHost()
                           : new ScaleHost();

        var config = new CommonScaleConfiguration()
        {
            Name = "M",
            MeasurePattern = "Measure!",
            Status = DeviceConfigurationStatus.Runnable
        };
        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.CreateSucceeded );

        var scale = (IActiveDevice?)host.Find( "M" );
        Debug.Assert( scale != null );
        scale.IsRunning.ShouldBeFalse();

        var events = new EventCollector( scale, useAllEvent == "UseAllEvent" );

        // Starts the device.
        (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();
        scale.IsRunning.ShouldBeTrue();

        // Let it run to have at least 2 measures. A loaded machine delays the timer of the measures: the waits are not
        // timed, only the CancelAfter bounds the test.
        await WaitForAsync( () => events.Snapshot().OfType<ICommonScaleMeasureEvent>().Count() >= 2, cancellation );

        if( mode == "StoppedReset" )
        {
            (await scale.StopAsync( TestHelper.Monitor )).ShouldBeTrue();
        }

        // Sends a reset command.
        // This command is StoppedBehavior => DeviceCommandStoppedBehavior.RunAnyway;
        scale.UnsafeSendCommand( TestHelper.Monitor, type == "SimpleScale"
                                                        ? new SimpleScaleResetCommand()
                                                        : new ScaleResetCommand(), cancellation );

        if( mode == "StoppedReset" )
        {
            // Let the event be raised before restarting.
            await WaitForAsync( () => events.Snapshot().Any( IsReset ), cancellation );
            (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();
        }

        // Let it run to have at least one measure after the reset.
        await WaitForAsync( () => events.Snapshot().SkipWhile( e => !IsReset( e ) ).OfType<ICommonScaleMeasureEvent>().Any(), cancellation );

        // Stops it.
        (await scale.StopAsync( TestHelper.Monitor )).ShouldBeTrue();
        scale.IsRunning.ShouldBeFalse();

        // The measures keep coming while the device runs: a run of consecutive measures counts as one.
        var sequence = new List<string>();
        foreach( var e in events.GetScaleEvents() )
        {
            if( e != "Measure!" || sequence.Count == 0 || sequence[^1] != "Measure!" ) sequence.Add( e );
        }
        if( mode == "StoppedReset" )
        {
            sequence.ShouldBe( [ "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                 "Measure!",
                                 "Device 'ScaleHost/M' status changed: Stopped (StoppedCall).",
                                 "Reset",
                                 "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                 "Measure!",
                                 "Device 'ScaleHost/M' status changed: Stopped (StoppedCall)." ] );
        }
        else
        {
            sequence.ShouldBe( [ "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                 "Measure!",
                                 "Reset",
                                 "Measure!",
                                 "Device 'ScaleHost/M' status changed: Stopped (StoppedCall)." ] );
        }

        // The scale sums its values until a reset: its measures grow, the first one after the reset is lower.
        var all = events.Snapshot();
        var before = all.TakeWhile( e => !IsReset( e ) ).OfType<ICommonScaleMeasureEvent>().Select( e => e.Measure ).ToArray();
        var after = all.SkipWhile( e => !IsReset( e ) ).OfType<ICommonScaleMeasureEvent>().Select( e => e.Measure ).ToArray();
        before.Length.ShouldBeGreaterThanOrEqualTo( 2 );
        after.Length.ShouldBeGreaterThanOrEqualTo( 1 );
        before[^1].ShouldBeGreaterThan( before[0] );
        before[^1].ShouldBeGreaterThan( after[0] );

        await host.ClearAsync( TestHelper.Monitor, waitForDeviceDestroyed: true );
    }

    [TestCase( "SimpleScale" )]
    [TestCase( "Scale" )]
    [CancelAfter( 10000 )]
    public async Task event_loop_can_call_async_device_methods_so_that_a_device_CAN_auto_start_itself_Async( string type, CancellationToken cancellation )
    {
        IDeviceHost host = type == "SimpleScale"
                           ? new SimpleScaleHost()
                           : new ScaleHost();
        var config = new CommonScaleConfiguration()
        {
            Name = "M",
            StopOnNegativeValue = true,
            Status = DeviceConfigurationStatus.Runnable
        };

        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.CreateSucceeded );
        var scale = host.Find( "M" );
        Debug.Assert( scale != null );

        // The lifetime events are raised in order: the running/stopped transitions are recorded, none is missed
        // (the device is stopped only for 10 * PhysicalRate before it restarts itself). The record starts with the first
        // start (the event of the creation may still be on its way). The waits below are not timed: the measures come
        // from a timer that a loaded machine delays, only the CancelAfter bounds the test.
        var transitions = new List<bool>();
        scale.LifetimeEvent.Sync += ( m, e ) =>
        {
            bool running = e.DeviceStatus.IsRunning;
            lock( transitions )
            {
                if( transitions.Count == 0 ? running : transitions[^1] != running ) transitions.Add( running );
            }
        };
        bool[] Transitions() { lock( transitions ) return transitions.ToArray(); }

        (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();

        // A negative value has 10% probability to occur, The random seed is fixed.
        // It appears below 8 measures.
        await WaitForAsync( () => Transitions().Length >= 2, cancellation );
        Transitions().ShouldBe( [true, false], "We obtained a negative value." );
        scale.IsRunning.ShouldBeFalse();

        config.AllowUnattendedRestartAfterStopOnNegativeValue = true;
        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.UpdateSucceeded );

        // Restarts the device.
        (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();

        // A negative value again stops the device, then the internals restart it.
        await WaitForAsync( () => Transitions().Length >= 5, cancellation );
        Transitions().ShouldBe( [true, false, true, false, true], "We obtained a negative value again and the device has been started from the event loop!" );
        scale.IsRunning.ShouldBeTrue();

        await host.ClearAsync( TestHelper.Monitor, waitForDeviceDestroyed: true );
    }

    static bool IsReset( object e ) => e is ScaleResetEvent or SimpleScaleResetEvent;

    static async Task WaitForAsync( Func<bool> condition, CancellationToken cancellation )
    {
        while( !condition() ) await Task.Delay( 10, cancellation );
    }

    [TestCase( "UseAllEvent", "Scale" )]
    [TestCase( "DeviceEvent", "Scale" )]
    [TestCase( "UseAllEvent", "SimpleScale" )]
    [TestCase( "DeviceEvent", "SimpleScale" )]
    [CancelAfter( 10000 )]
    public async Task stress_event_test_Async( string eType, string scaleType, CancellationToken cancellation )
    {
        using var ensureMonitoring = TestHelper.Monitor.OpenInfo( $"{nameof( stress_event_test_Async )}(\"{eType}\",\"{scaleType}\")" );
        IDeviceHost host = scaleType == "SimpleScale"
                           ? new SimpleScaleHost()
                           : new ScaleHost();
        var config = new CommonScaleConfiguration()
        {
            Name = "M",
            AlwaysPositiveMeasure = true,
            PhysicalRate = 10,
            MeasureStep = 1,
            Status = DeviceConfigurationStatus.Runnable,
            // We use DebugPostEvent that is sent as an immediate command for SimpleActiveDevice.
            // This guaranties that all the DebugPostEvent we need to send (100) will be handled
            // without an intermediate regular command.
            BaseImmediateCommandLimit = 1000
        };

        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.CreateSucceeded );
        var device = (IActiveDevice?)host.Find( "M" );
        Debug.Assert( device != null );

        int debugPostEventCount = 0;
        int measureEventCount = 0;

        Scale? scale = device as Scale;
        SimpleScale? simple = device as SimpleScale;

        if( scale != null )
        {
            if( eType == "UseAllEvent" )
            {
                scale.AllEvent.Sync += OnScaleDeviceOrAllEvent;
            }
            else
            {
                scale.DeviceEvent.Sync += OnScaleDeviceOrAllEvent;
            }
        }
        else if( simple != null )
        {
            if( eType == "UseAllEvent" )
            {
                simple.AllEvent.Sync += OnSimpleScaleDeviceOrAllEvent;
            }
            else
            {
                simple.DeviceEvent.Sync += OnSimpleScaleDeviceOrAllEvent;
            }
        }
        else throw new NotSupportedException();

        void OnScaleDeviceOrAllEvent( IActivityMonitor monitor, BaseDeviceEvent e )
        {
            if( e is DeviceLifetimeEvent ) return; // AllEvent: the start and the stop.
            if( e is ScaleMeasureEvent m )
            {
                if( m.ToString() == "DebugPostEvent" )
                {
                    Interlocked.Increment( ref debugPostEventCount );
                }
                else
                {
                    Interlocked.Increment( ref measureEventCount );
                }
            }
            else
            {
                Throw.Exception( "We should only receive ScaleMeasureEvent (some of them being fake DebugPostEvent)." );
            }
        }

        void OnSimpleScaleDeviceOrAllEvent( IActivityMonitor monitor, BaseDeviceEvent e )
        {
            if( e is DeviceLifetimeEvent ) return; // AllEvent: the start and the stop.
            if( e is SimpleScaleMeasureEvent m )
            {
                if( m.ToString() == "DebugPostEvent" )
                {
                    Interlocked.Increment( ref debugPostEventCount );
                }
                else
                {
                    Interlocked.Increment( ref measureEventCount );
                }
            }
            else
            {
                Throw.Exception( "We should only receive SimpleScaleMeasureEvent (some of them being fake DebugPostEvent)." );
            }
        }

        #region Test1: Running device: receiving all DebugPostEvent and some MeasureEvent.
        await device.StartAsync( TestHelper.Monitor );
        device.IsRunning.ShouldBeTrue();

        for( int i = 0; i < 100; ++i )
        {
            BaseActiveDeviceEvent ev = scale != null
                                        ? new ScaleMeasureEvent( scale, double.MaxValue, "DebugPostEvent" )
                                        : new SimpleScaleMeasureEvent( simple!, double.MaxValue, "DebugPostEvent" );
            device.DebugPostEvent( ev );
        }
        // 10ms per measure: the running device raises measure events along with the DebugPostEvent. A loaded machine
        // delays the timer of the measures (a few per second): the test waits for some of them, only the CancelAfter
        // bounds it.
        await WaitForAsync( () => Volatile.Read( ref measureEventCount ) >= 10, cancellation );

        await SendStopAndWaitForSynchronizationAsync( scaleType, device, cancellation );

        TestHelper.Monitor.Info( $"Results '{scaleType}': DebugPostEventCount = {debugPostEventCount}, MeasureEventCount = {measureEventCount}." );
        debugPostEventCount.ShouldBe( 100 );
        measureEventCount.ShouldBeGreaterThanOrEqualTo( 10 );

        #endregion

        #region Test2: Stopped device: no more MeasureEvent. This tests the WaitForSynchronizationAsync.
        // Sets the command 
        debugPostEventCount = measureEventCount = 0;
        for( int i = 0; i < 100; ++i )
        {
            BaseActiveDeviceEvent ev = scale != null
                                        ? new ScaleMeasureEvent( scale, double.MaxValue, "DebugPostEvent" )
                                        : new SimpleScaleMeasureEvent( simple!, double.MaxValue, "DebugPostEvent" );
            device.DebugPostEvent( ev );
        }
        await SendStopAndWaitForSynchronizationAsync( scaleType, device, cancellation );
        debugPostEventCount.ShouldBe( 100 );
        measureEventCount.ShouldBe( 0 );
        #endregion

        await host.ClearAsync( TestHelper.Monitor, waitForDeviceDestroyed: true );
    }

    static async Task SendStopAndWaitForSynchronizationAsync( string scaleType, IActiveDevice device, CancellationToken cancellation )
    {
        // Uses SendCommand here instead of calling StopAsync: WaitForSynchronizationAsync will do its job. 
        BaseStopDeviceCommand stop = scaleType == "SimpleScale"
                                   ? new StopDeviceCommand<SimpleScaleHost>()
                                   : new StopDeviceCommand<ScaleHost>();
        stop.ImmediateSending = false;
        device.UnsafeSendCommand( TestHelper.Monitor, stop, cancellation ).ShouldBeTrue();

        (await device.WaitForSynchronizationAsync( true, cancel: cancellation )).ShouldBe( WaitForSynchronizationResult.Success );

        device.IsRunning.ShouldBeFalse();
    }
}
