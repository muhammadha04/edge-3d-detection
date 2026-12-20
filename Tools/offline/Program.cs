// Offline test runner: compiles the real pipeline + annotation sources with mono against UnityShim.cs.
using System;

public static class Program
{
    public static int Main(string[] args)
    {
        QuestDetect3D.Log.Verbose = Array.IndexOf(args, "-v") >= 0;
        if (Array.IndexOf(args, "--write-fixture") >= 0)
        {
            var path = QuestDetect3D.Tests.AnnotationLogicTests.FixturePath;
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, QuestDetect3D.Tests.AnnotationLogicTests.FixtureJson());
            Console.WriteLine("wrote " + path);
        }

        if (Array.IndexOf(args, "--table-room") >= 0)
        {
            // diagnosis: one table-room walk with tracker events
            QuestDetect3D.Tests.TrackerTests.Debug = true;
            QuestDetect3D.ObjectTracker.AssignByDistance = Array.IndexOf(args, "--assign-quality") < 0;
            QuestDetect3D.ObjectTracker.SkipSameFrameDuplicates = Array.IndexOf(args, "--no-dup-skip") < 0;
            QuestDetect3D.ObjectTracker.PartialNoBirth = Array.IndexOf(args, "--partial-birth") < 0;
        QuestDetect3D.TrackedObject.PartialAsSighting = Array.IndexOf(args, "--partial-geometry") < 0;
        QuestDetect3D.OverlapResolver.Enabled = Array.IndexOf(args, "--allow-overlap") < 0;
            QuestDetect3D.Log.Verbose |= Array.IndexOf(args, "--verbose") >= 0;
            var seed = Array.IndexOf(args, "--seed") >= 0 ? int.Parse(args[Array.IndexOf(args, "--seed") + 1]) : 21;
            Console.WriteLine(QuestDetect3D.Tests.TrackerTests.Simulate(seed));
            return 0;
        }

        var pipeline = QuestDetect3D.Tests.PipelineTests.RunAll();
        Console.Write(pipeline.ToString());
        var masks = QuestDetect3D.Tests.MaskTests.RunAll();
        Console.Write(masks.ToString());
        var trackerTests = QuestDetect3D.Tests.TrackerTests.RunAll();
        Console.Write(trackerTests.ToString());
        var annotation = QuestDetect3D.Tests.AnnotationTests.RunAll();
        Console.Write(annotation.ToString());
        return pipeline.Failed + masks.Failed + trackerTests.Failed + annotation.Failed == 0 ? 0 : 1;
    }
}
