# The room lock lasts five seconds. Poll only for known finishers when possible.
# If state information is missing, allow up to three seconds for late scores.
undef $/;
my $s = <STDIN>;
my $old = q{                    SoloScore[] retrievedScores = [];

                    while (!cts.IsCancellationRequested)
                    {
                        retrievedScores = (await db.GetAllScoresForPlaylistItem(Room.Settings.PlaylistItemId)).ToArray();

                        if (retrievedScores.Length == State.Users.Count)
                            break;

                        await Task.Delay(1000, CancellationToken.None);
                    }};
my $new = q{                    // TomYum (patch-results-wait.pl): a quitting player sends no result. When no
                    // finisher is known, allow a short grace period instead of assuming everybody quit.
                    int[] expected = Room.Users.Where(u => State.Users.ContainsKey(u.UserID)
                                                          && (u.State == MultiplayerUserState.FinishedPlay || u.State == MultiplayerUserState.Results))
                                         .Select(u => u.UserID).ToArray();
                    if (expected.Length == 0)
                    {
                        expected = State.Users.Keys.ToArray();
                        if (ScoreRetrievalWaitTime > TimeSpan.FromSeconds(3))
                            cts.CancelAfter(TimeSpan.FromSeconds(3));
                    }

                    SoloScore[] retrievedScores = [];

                    while (!cts.IsCancellationRequested)
                    {
                        retrievedScores = (await db.GetAllScoresForPlaylistItem(Room.Settings.PlaylistItemId))
                                          .Where(score => State.Users.ContainsKey((int)score.user_id)).ToArray();

                        if (expected.All(id => retrievedScores.Any(score => score.user_id == id)))
                            break;

                        await Task.Delay(250, CancellationToken.None);
                    }};
my $n = () = $s =~ /\Q$old\E/g;
die "ResultsStage wait loop not found exactly once ($n)\n" unless $n == 1;
$s =~ s/\Q$old\E/$new/;
print $s;
