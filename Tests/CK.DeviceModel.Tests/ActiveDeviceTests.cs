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
        // The events are raised by the device's loops: read them through Snapshot().
        readonly List<object> Events = new List<object>();

        public EventCollector( IActiveDevice device, bool useAllEvent )
        {
            if( useAllEvent )
            {
                device.AllEvent.Sync += ( m, e ) => LockedAdd( e );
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
        /// Gets a copy of the events collected so far.
        /// </summary>
        public List<object> Snapshot()
        {
            lock( Events )
            {
                return new List<object>( Events );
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
        /// Same as <see cref="GetScaleEvents"/> with consecutive measures merged into one: how many measures a running
        /// device raises depends on its timer, that a busy machine delays.
        /// </summary>
        public IEnumerable<string> GetScaleEventsWithMergedMeasures()
        {
            string? previous = null;
            foreach( var e in GetScaleEvents() )
            {
                if( e != previous || e != "Measure!" ) yield return e;
                previous = e;
            }
        }

        /// <summary>
        /// Waits until the events collected so far satisfy a condition (the test's CancelAfter bounds the wait).
        /// </summary>
        public async Task WaitForAsync( Func<List<object>, bool> condition, CancellationToken cancellation )
        {
            while( !condition( Snapshot() ) )
            {
                await Task.Delay( 10, cancellation );
            }
        }

        public static bool IsReset( object e ) => e is ScaleResetEvent or SimpleScaleResetEvent;

    }


    [TestCase( "SimpleScale", "RunningReset", "UseAllEvent" )]
    [TestCase( "SimpleScale", "RunningReset", "UseLifetimeAndDeviceEvent" )]
    [TestCase( "SimpleScale", "StoppedReset", "UseAllEvent" )]
    [TestCase( "SimpleScale", "StoppedReset", "UseLifetimeAndDeviceEvent" )]
    [CancelAfter( 3000 )]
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

        // Lets it run until it has at least 2 measures (a fixed delay is not enough on a busy machine).
        await events.WaitForAsync( e => e.OfType<ICommonScaleMeasureEvent>().Count() >= 2, cancellation );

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
            // Waits for the reset event before restarting.
            await events.WaitForAsync( e => e.Any( EventCollector.IsReset ), cancellation );
            (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();
        }

        // Lets it run until it has a measure after the reset.
        await events.WaitForAsync( e => e.SkipWhile( x => !EventCollector.IsReset( x ) ).OfType<ICommonScaleMeasureEvent>().Any(), cancellation );

        // Stops it.
        (await scale.StopAsync( TestHelper.Monitor )).ShouldBeTrue();
        scale.IsRunning.ShouldBeFalse();

        if( mode == "StoppedReset" )
        {
            events.GetScaleEventsWithMergedMeasures()
                         .ShouldBe( [ "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                      "Measure!",
                                      "Device 'ScaleHost/M' status changed: Stopped (StoppedCall).",
                                      "Reset",
                                      "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                      "Measure!",
                                      "Device 'ScaleHost/M' status changed: Stopped (StoppedCall)." ] );
        }
        else
        {
            events.GetScaleEventsWithMergedMeasures()
                         .ShouldBe( new[] { "Device 'ScaleHost/M' status changed: Running (StartCall).",
                                                           "Measure!",
                                                           "Reset",
                                                           "Measure!",
                                                           "Device 'ScaleHost/M' status changed: Stopped (StoppedCall)." } );
        }

        // The measures grow until the reset (the sum accumulates), the first one after the reset is smaller.
        var all = events.Snapshot();
        int reset = all.FindIndex( EventCollector.IsReset );
        var before = all.Take( reset ).OfType<ICommonScaleMeasureEvent>().Select( e => e.Measure ).ToArray();
        var after = all.Skip( reset ).OfType<ICommonScaleMeasureEvent>().Select( e => e.Measure ).ToArray();
        before.Length.ShouldBeGreaterThanOrEqualTo( 2 );
        before[^1].ShouldBeGreaterThan( before[0] );
        after[0].ShouldBeLessThan( before[^1] );

        await host.ClearAsync( TestHelper.Monitor, waitForDeviceDestroyed: true );
    }

    [TestCase( "SimpleScale" )]
    [TestCase( "Scale" )]
    [CancelAfter( 3000 )]
    public async Task event_loop_can_call_async_device_methods_so_that_a_device_CAN_auto_start_itself_Async( string type, CancellationToken cancellation )
    {
        IDeviceHost host = type == "SimpleScale"
                           ? new SimpleScaleHost()
                           : new ScaleHost();
        var config = new CommonScaleConfiguration()
        {
            Name = "M",
            StopOnNegativeValue = true,
            Status = DeviceConfigurationStatus.RunnableStarted
        };

        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.CreateAndStartSucceeded );
        var scale = host.Find( "M" );
        Debug.Assert( scale != null );

        scale.IsRunning.ShouldBeTrue();

        // A negative value has 10% probability to occur, The random seed is fixed.
        // It appears below 8 measures.
        await Task.Delay( 8 * config.PhysicalRate, cancellation );

        scale.IsRunning.ShouldBeFalse( "We obtained a negative value." );

        config.AllowUnattendedRestartAfterStopOnNegativeValue = true;
        (await host.EnsureDeviceAsync( TestHelper.Monitor, config )).ShouldBe( DeviceApplyConfigurationResult.UpdateSucceeded );

        // Restarts the device.
        (await scale.StartAsync( TestHelper.Monitor )).ShouldBeTrue();
        scale.IsRunning.ShouldBeTrue();

        // Wait again for a negative value.
        await Task.Delay( 8 * config.PhysicalRate, cancellation );

        scale.IsRunning.ShouldBeFalse( "We obtained a negative value again." );

        // Wait for the internals to restart.
        await Task.Delay( 50 * config.PhysicalRate, cancellation );
        scale.IsRunning.ShouldBeTrue( "The device has been started from the event loop!" );

        await host.ClearAsync( TestHelper.Monitor, waitForDeviceDestroyed: true );
    }

    [TestCase( "UseAllEvent", "Scale" )]
    [TestCase( "DeviceEvent", "Scale" )]
    [TestCase( "UseAllEvent", "SimpleScale" )]
    [TestCase( "DeviceEvent", "SimpleScale" )]
    [CancelAfter( 2000 )]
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
            if( eType == "AllEvent" )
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
            if( eType == "AllEvent" )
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
            if( e is ScaleMeasureEvent m )
            {
                if( m.ToString() == "DebugPostEvent" )
                {
                    ++debugPostEventCount;
                }
                else
                {
                    ++measureEventCount;
                }
            }
            else
            {
                Throw.Exception( "We should only receive ScaleMeasureEvent (some of them being fake DebugPostEvent)." );
            }
        }

        void OnSimpleScaleDeviceOrAllEvent( IActivityMonitor monitor, BaseDeviceEvent e )
        {
            if( e is SimpleScaleMeasureEvent m )
            {
                if( m.ToString() == "DebugPostEvent" )
                {
                    ++debugPostEventCount;
                }
                else
                {
                    ++measureEventCount;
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
        // Waiting for 1000 ms.
        // 10ms per event => we should receive 100 measure events (and 100 DebugPostEvent).
        // In practice, 10 ms for the timer is short. We should receive at least half of them here.
        await Task.Delay( 1000,cancellation );

        await SendStopAndWaitForSynchronizationAsync( scaleType, device, cancellation );

        TestHelper.Monitor.Info( $"Results '{scaleType}': DebugPostEventCount = {debugPostEventCount}, MeasureEventCount = {measureEventCount}." );
        debugPostEventCount.ShouldBe( 100 );
        measureEventCount.ShouldBeGreaterThanOrEqualTo( 50 );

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
